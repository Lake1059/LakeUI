Imports System.Buffers
Imports System.Drawing.Imaging
Imports System.Numerics
Imports System.Runtime.InteropServices
Imports Vortice.DXGI
Imports System.Runtime.CompilerServices
Imports Vortice.Direct2D1
Imports Vortice.Mathematics

''' <summary>
''' D3D_ImageCache 将 Image/Icon/Bitmap 上传为 GPU bitmap，并按 source identity、尺寸、frame index、device generation 建 key。
''' 它缓存 GPU bitmap，不缓存预缩放 CPU bitmap；图片缩放由 GPU sampler 完成。
''' CPU 解码只允许短生命周期 staging；动图纹理按帧索引复用并受全局缓存预算约束，源 Image 所有权仍属于调用方。
''' </summary>
Public NotInheritable Class D3D_ImageCache
    Implements IDisposable

    ' 保留对象身份但不让 GPU cache key 延长调用方 Image 的寿命。
    Private Shared ReadOnly _imageIdentities As New ConditionalWeakTable(Of Image, D3D_ImageIdentity)()
    Private Shared ReadOnly _createImageIdentity As ConditionalWeakTable(Of Image, D3D_ImageIdentity).CreateValueCallback = AddressOf CreateImageIdentity
    Private Shared _nextImageIdentity As Long

    Private ReadOnly _textureCache As D3D_TextureCache
    Private _disposed As Boolean

    Private NotInheritable Class D3D_ImageIdentity
        Public Sub New(value As Long)
            Me.Value = value
        End Sub

        Public ReadOnly Property Value As Long
    End Class

    Private Shared Function GetImageIdentity(image As Image) As Long
        Return _imageIdentities.GetValue(image, _createImageIdentity).Value
    End Function

    Private Shared Function CreateImageIdentity(image As Image) As D3D_ImageIdentity
        Return New D3D_ImageIdentity(Threading.Interlocked.Increment(_nextImageIdentity))
    End Function

    Public Sub New(textureCache As D3D_TextureCache)
        _textureCache = textureCache
    End Sub

    Public Function GetBitmap(context As D3D_PaintContext, image As Image, Optional frameIndex As Integer = 0) As ID2D1Bitmap1
        Return GetImage(context, image, frameIndex, compact:=False)?.Bitmap
    End Function

    Private Function GetImage(context As D3D_PaintContext, image As Image, frameIndex As Integer, compact As Boolean) As CachedImage
        If _disposed Then Throw New ObjectDisposedException(NameOf(D3D_ImageCache))
        ArgumentNullException.ThrowIfNull(context)
        If image Is Nothing Then Return Nothing
        SyncLock image
            Try
                Dim width = image.Width, height = image.Height
                If width <= 0 OrElse height <= 0 Then Return Nothing
                context.BeginTextureUse()
                Dim generation = context.DeviceGeneration
                Dim identity = GetImageIdentity(image)
                Dim revision = D3D_HdrOutput.ImageRevision
                Dim fullKey As New D3D_ImageTextureKey(identity, width, height, frameIndex, revision, generation, False)
                Dim compactKey As New D3D_ImageTextureKey(identity, width, height, frameIndex, revision, generation, True)
                Dim key = fullKey
                If compact Then
                    compact = Not _textureCache.ContainsTexture(Of CachedImage)(fullKey, generation)
                    If compact Then key = compactKey
                ElseIf _textureCache.PeekTexture(Of CachedImage)(compactKey, generation)?.CanDrawAsBitmap Then
                    key = compactKey
                End If
                Return _textureCache.AcquireSizedTexture(key, generation,
                    Function() UploadImage(context.DeviceContext, image, width, height, compact), Function(resource) resource.Bytes)
            Catch ex As ArgumentException
                Return Nothing
            Catch ex As ObjectDisposedException
                Return Nothing
            End Try
        End SyncLock
    End Function

    Friend Sub DrawAnimationFrame(context As D3D_PaintContext, frame As D3D_AnimationFrameDecoder, dest As RectangleF, source As RectangleF)
        context.BeginTextureUse()
        Dim dc = context.DeviceContext
        Dim texture = _textureCache.AcquireTexture(frame.CacheKey, context.DeviceGeneration, frame.Pixels.LongLength,
            Function()
                Dim props As New BitmapProperties1(New Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.None)
                Dim pinned = GCHandle.Alloc(frame.Pixels, GCHandleType.Pinned)
                Try
                    Return dc.CreateBitmap(New SizeI(frame.Width, frame.Height), pinned.AddrOfPinnedObject(), CUInt(frame.Width * 4), props)
                Finally
                    pinned.Free()
                End Try
            End Function)
        Dim region As Vortice.RawRectF? = D3D_PaintContext.ToRawRect(source)
        dc.DrawBitmap(texture, D3D_PaintContext.ToRawRect(dest), 1.0F, InterpolationMode.HighQualityCubic, region, Nothing)
    End Sub

    Public Sub DrawImage(context As D3D_PaintContext,
                         image As Image,
                         destination As RectangleF,
                         Optional source As RectangleF? = Nothing,
                         Optional opacity As Single = 1.0F,
                         Optional frameIndex As Integer = 0,
                         Optional interpolation As InterpolationMode = InterpolationMode.HighQualityCubic)
        ArgumentNullException.ThrowIfNull(context)
        If destination.Width <= 0 OrElse destination.Height <= 0 OrElse opacity <= 0 Then Return
        opacity = Math.Min(1.0F, opacity)
        ' DrawImage applies an image rectangle before filtering, so keep the DrawBitmap path
        ' for callers with a source crop or opacity/interpolation that the effect cannot match.
        Dim compact = Not source.HasValue AndAlso opacity = 1 AndAlso
            (interpolation = InterpolationMode.Linear OrElse interpolation = InterpolationMode.NearestNeighbor) AndAlso
            IsPixelAligned(context.DeviceContext, destination)
        Dim resource = GetImage(context, image, frameIndex, compact)
        If resource Is Nothing Then Return
        resource.Draw(context.DeviceContext, destination, source, opacity, interpolation)
    End Sub

    Private Shared Function IsPixelAligned(context As ID2D1DeviceContext, bounds As RectangleF) As Boolean
        ' Bitmap edge coverage at fractional coordinates differs from DrawImage's effect bounds.
        Dim transform = context.Transform
        If transform.M12 <> 0 OrElse transform.M21 <> 0 OrElse transform.M11 <= 0 OrElse transform.M22 <= 0 Then Return False
        Dim xScale As Single = 1, yScale As Single = 1
        If context.UnitMode = UnitMode.Dips Then
            context.GetDpi(xScale, yScale)
            xScale /= 96
            yScale /= 96
        End If
        Dim left = (bounds.Left * transform.M11 + transform.M31) * xScale
        Dim top = (bounds.Top * transform.M22 + transform.M32) * yScale
        Dim right = (bounds.Right * transform.M11 + transform.M31) * xScale
        Dim bottom = (bounds.Bottom * transform.M22 + transform.M32) * yScale
        Return left = MathF.Round(left) AndAlso top = MathF.Round(top) AndAlso
               right = MathF.Round(right) AndAlso bottom = MathF.Round(bottom)
    End Function

    Public Sub Invalidate()
        _textureCache.ReleaseWhere(Function(key) TypeOf key Is D3D_ImageTextureKey)
    End Sub

    Public Function ReleaseImage(image As Image) As Boolean
        If image Is Nothing Then Return False
        Dim identity As D3D_ImageIdentity = Nothing
        If Not _imageIdentities.TryGetValue(image, identity) OrElse identity Is Nothing Then Return False
        Return _textureCache.ReleaseWhere(
            Function(key)
                If Not TypeOf key Is D3D_ImageTextureKey Then Return False
                Return DirectCast(key, D3D_ImageTextureKey).ImageIdentity = identity.Value
            End Function)
    End Function

    Private Structure D3D_ImageTextureKey
        Implements IEquatable(Of D3D_ImageTextureKey)

        Friend ReadOnly ImageIdentity As Long
        Private ReadOnly _width As Integer
        Private ReadOnly _height As Integer
        Private ReadOnly _frameIndex As Integer
        Private ReadOnly _imageRevision As Integer
        Private ReadOnly _generation As Integer
        Private ReadOnly _compact As Boolean

        Friend Sub New(imageIdentity As Long, width As Integer, height As Integer, frameIndex As Integer, imageRevision As Integer, generation As Integer, compact As Boolean)
            Me.ImageIdentity = imageIdentity
            _width = width
            _height = height
            _frameIndex = frameIndex
            _imageRevision = imageRevision
            _generation = generation
            _compact = compact
        End Sub

        Public Overloads Function Equals(other As D3D_ImageTextureKey) As Boolean Implements IEquatable(Of D3D_ImageTextureKey).Equals
            Return ImageIdentity = other.ImageIdentity AndAlso _width = other._width AndAlso _height = other._height AndAlso
                   _frameIndex = other._frameIndex AndAlso _imageRevision = other._imageRevision AndAlso _generation = other._generation AndAlso _compact = other._compact
        End Function

        Public Overrides Function Equals(obj As Object) As Boolean
            Return TypeOf obj Is D3D_ImageTextureKey AndAlso Equals(DirectCast(obj, D3D_ImageTextureKey))
        End Function

        Public Overrides Function GetHashCode() As Integer
            Return HashCode.Combine(ImageIdentity, _width, _height, _frameIndex, _imageRevision, _generation, _compact)
        End Function
    End Structure

    Private Shared Function UploadImage(context As ID2D1DeviceContext,
                                        image As Image,
                                        width As Integer,
                                        height As Integer, compact As Boolean) As CachedImage
        Dim sourceBitmap = TryCast(image, Bitmap)
        If sourceBitmap IsNot Nothing AndAlso sourceBitmap.PixelFormat = PixelFormat.Format32bppPArgb AndAlso Not D3D_HdrOutput.ShouldMapImages Then
            Return CreateBitmapFromLockedPArgb(context, sourceBitmap, compact)
        End If

        Using staging As New Bitmap(width, height, PixelFormat.Format32bppPArgb)
            staging.SetResolution(96.0F, 96.0F)
            Using g = Graphics.FromImage(staging)
                g.CompositingMode = Drawing2D.CompositingMode.SourceCopy
                g.DrawImage(image, 0, 0, width, height)
            End Using
            D3D_HdrOutput.MapBitmapForImageUpload(staging)

            Return CreateBitmapFromLockedPArgb(context, staging, compact)
        End Using
    End Function

    Private Shared Function CreateBitmapFromLockedPArgb(context As ID2D1DeviceContext, bitmap As Bitmap, compact As Boolean) As CachedImage
        Dim bounds As New Rectangle(0, 0, bitmap.Width, bitmap.Height)
        Dim analysis As D3D_BitmapStorage.BgraAnalysis
        Dim texture = UploadBitmap(context, bitmap, bounds, compact, analysis)
        If texture Is Nothing Then Return New CachedImage(analysis.FirstPixel)
        Try
            Dim format = texture.PixelFormat.Format
            Dim bytes = CLng(bounds.Width) * bounds.Height * D3D_BitmapStorage.PixelBytes(format)
            Return New CachedImage(context, texture, bytes)
        Catch
            texture.Dispose()
            Throw
        End Try
    End Function

    Friend Shared Function UploadBitmap(context As ID2D1DeviceContext, bitmap As Bitmap, bounds As Rectangle) As ID2D1Bitmap1
        Dim analysis As D3D_BitmapStorage.BgraAnalysis
        Return UploadBitmap(context, bitmap, bounds, False, analysis)
    End Function

    Private Shared Function UploadBitmap(context As ID2D1DeviceContext, bitmap As Bitmap, bounds As Rectangle,
                                         compact As Boolean, ByRef analysis As D3D_BitmapStorage.BgraAnalysis) As ID2D1Bitmap1
        Dim rowBytes = bounds.Width * 4
        Dim length = rowBytes * bounds.Height
        Dim pixels As Byte() = Nothing
        Dim converted As Byte() = Nothing
        Dim pinned As GCHandle
        Dim data = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb)
        Try
            pixels = ArrayPool(Of Byte).Shared.Rent(length)
            For y = 0 To bounds.Height - 1
                Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * rowBytes, rowBytes)
            Next
            analysis = D3D_BitmapStorage.Analyze(pixels, length, findSolid:=compact)
            If analysis.Solid Then Return Nothing

            Dim format = D3D_BitmapStorage.ColorFormat(analysis.Opaque)
            If compact AndAlso analysis.Gray Then
                Dim gray = If(analysis.Opaque, Format.R8_UNorm, Format.R8G8_UNorm)
                If context.IsDxgiFormatSupported(gray) Then format = gray
            End If
            If Not CBool(context.IsDxgiFormatSupported(format)) Then format = Format.B8G8R8A8_UNorm
            Dim stride = bounds.Width * D3D_BitmapStorage.PixelBytes(format)
            ' For 1/2/4-byte outputs each row can be repacked at or before its input offset.
            Dim storage = pixels
            If stride > rowBytes Then
                converted = ArrayPool(Of Byte).Shared.Rent(stride * bounds.Height)
                storage = converted
            End If
            If format <> Format.B8G8R8A8_UNorm Then
                For y = 0 To bounds.Height - 1
                    D3D_BitmapStorage.PackRow(pixels, y * rowBytes, storage, y * stride, bounds.Width, format)
                Next
            End If
            pinned = GCHandle.Alloc(storage, GCHandleType.Pinned)
            Dim grayShader = format = Format.R8_UNorm OrElse format = Format.R8G8_UNorm
            Dim alpha = If(grayShader OrElse analysis.Opaque, Vortice.DCommon.AlphaMode.Ignore, Vortice.DCommon.AlphaMode.Premultiplied)
            Dim props As New BitmapProperties1(New Vortice.DCommon.PixelFormat(format, alpha), 96, 96, BitmapOptions.None)
            Return context.CreateBitmap(New SizeI(bounds.Width, bounds.Height), pinned.AddrOfPinnedObject(), CUInt(stride), props)
        Finally
            If pinned.IsAllocated Then pinned.Free()
            If converted IsNot Nothing Then ArrayPool(Of Byte).Shared.Return(converted)
            If pixels IsNot Nothing Then ArrayPool(Of Byte).Shared.Return(pixels)
            bitmap.UnlockBits(data)
        End Try
    End Function

    Private NotInheritable Class CachedImage
        Implements IDisposable

        Friend ReadOnly Bitmap As ID2D1Bitmap1
        Friend ReadOnly Bytes As Long
        Private ReadOnly gray As Effects.ColorMatrix
        Private ReadOnly solidColor As Color4

        Friend ReadOnly Property CanDrawAsBitmap As Boolean
            Get
                Return Bitmap IsNot Nothing AndAlso gray Is Nothing
            End Get
        End Property

        Friend Sub New(pixel As UInteger)
            ' Constant entries are charged a small amount to bound their metadata in the LRU.
            Bytes = 64
            Dim alpha = (pixel >> 24) And 255UI
            If alpha > 0 Then
                solidColor = New Color4(((pixel >> 16) And 255UI) / CSng(alpha),
                                        ((pixel >> 8) And 255UI) / CSng(alpha), (pixel And 255UI) / CSng(alpha), alpha / 255.0F)
            End If
        End Sub

        Friend Sub New(context As ID2D1DeviceContext, bitmap As ID2D1Bitmap1, bytes As Long)
            Me.Bitmap = bitmap
            Me.Bytes = bytes
            Dim format = bitmap.PixelFormat.Format
            If format <> Format.R8_UNorm AndAlso format <> Format.R8G8_UNorm Then Return
            Dim hasAlpha = format = Format.R8G8_UNorm
            Dim effect As New Effects.ColorMatrix(context)
            Try
                effect.Matrix = New Matrix5x4(1, 1, 1, 0,
                    0, 0, 0, If(hasAlpha, 1, 0),
                    0, 0, 0, 0,
                    0, 0, 0, If(hasAlpha, 0, 1),
                    0, 0, 0, 0)
                effect.AlphaMode = ColorMatrixAlphaMode.Straight
                effect.SetValue(Of BufferPrecision)(CUInt(Vortice.Direct2D1.Property.Precision), BufferPrecision.PerChannel16Float)
                effect.SetInput(0, bitmap, True)
                gray = effect
            Catch
                effect.Dispose()
                Throw
            End Try
        End Sub

        Friend Sub Draw(context As ID2D1DeviceContext, destination As RectangleF, source As RectangleF?, opacity As Single, interpolation As InterpolationMode)
            Dim target = D3D_PaintContext.ToRawRect(destination)
            If Bitmap Is Nothing Then
                If solidColor.A <= 0 Then Return
                Using brush = context.CreateSolidColorBrush(solidColor)
                    context.FillRectangle(target, brush)
                End Using
            ElseIf gray IsNot Nothing Then
                Dim transform = context.Transform
                Dim size = Bitmap.Size
                context.PushAxisAlignedClip(target, AntialiasMode.Aliased)
                Try
                    context.Transform = Matrix3x2.CreateScale(destination.Width / size.Width, destination.Height / size.Height) *
                        Matrix3x2.CreateTranslation(destination.X, destination.Y) * transform
                    Using output = gray.Output
                        context.DrawImage(output, Nothing, Nothing, interpolation, CompositeMode.SourceOver)
                    End Using
                Finally
                    context.Transform = transform
                    context.PopAxisAlignedClip()
                End Try
            Else
                Dim region As Vortice.RawRectF? = Nothing
                If source.HasValue Then region = D3D_PaintContext.ToRawRect(source.Value)
                context.DrawBitmap(Bitmap, target, opacity, interpolation, region, Nothing)
            End If
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            gray?.Dispose()
            Bitmap?.Dispose()
        End Sub
    End Class

    Public Sub Dispose() Implements IDisposable.Dispose
        If _disposed Then Return
        _disposed = True
        ' ImageCache 负责共享纹理缓存中的键空间；这里同步释放相关条目，
        ' 避免独立使用时一直保留 GPU 位图及其源 Image 引用。
        Try : Invalidate() : Catch : End Try
        GC.SuppressFinalize(Me)
    End Sub
End Class
