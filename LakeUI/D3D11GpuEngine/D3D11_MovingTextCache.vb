Imports System.Runtime.InteropServices
Imports Vortice.DCommon
Imports Vortice.Direct2D1
Imports Vortice.DXGI
Imports Vortice.Mathematics

Friend NotInheritable Class D3D11_MovingTextCache
    Implements D3D_IRenderCacheOwner

    Private Const MaxTileBytes As Long = 4L * 1024 * 1024
    Private ReadOnly entries As New Dictionary(Of Object, List(Of Tile))()
    Private generation As Integer = -1
    Private quality As (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode)
    Private bytes As Long
    Private lastUse As Long
    Private ReadOnly ownerThread As Integer = Environment.CurrentManagedThreadId

    Private Structure Tile
        Friend Bounds As Rectangle
        Friend Bitmap As ID2D1Bitmap1
    End Structure

    Friend Sub New()
        D3D_GpuCache.Register(Me)
    End Sub

    Private ReadOnly Property CacheBytes As Long Implements D3D_IRenderCacheOwner.CacheBytes
        Get
            Return Threading.Interlocked.Read(bytes)
        End Get
    End Property

    Private ReadOnly Property OldestUseTick As Long Implements D3D_IRenderCacheOwner.OldestUseTick
        Get
            If Environment.CurrentManagedThreadId <> ownerThread OrElse D3D_V5Presentation.IsRendering OrElse bytes = 0 Then Return Long.MaxValue
            Return lastUse
        End Get
    End Property

    Private Function TrimOldest() As Boolean Implements D3D_IRenderCacheOwner.TrimOldest
        If OldestUseTick = Long.MaxValue Then Return False
        Clear()
        Return True
    End Function

    Private Sub ReleaseAll() Implements D3D_IRenderCacheOwner.ReleaseAll
        TrimOldest()
    End Sub

    Friend Sub Clear()
        For Each tiles In entries.Values
            Release(tiles)
        Next
        entries.Clear()
        Threading.Interlocked.Exchange(bytes, 0L)
    End Sub

    Private Shared Sub Release(tiles As List(Of Tile))
        For Each tile In tiles
            tile.Bitmap.Dispose()
        Next
    End Sub

    Private Shared Function MovingTextKey(text As String, font As Font, size As SizeF, dpiScale As Single) As (String, Font, SizeF, Single)
        Return (text, font, size, dpiScale)
    End Function

    Private Function IsCurrent(deviceGeneration As Integer, currentQuality As (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode),
                               budget As Long) As Boolean
        Return generation = deviceGeneration AndAlso quality.Equals(currentQuality) AndAlso bytes <= budget
    End Function

    Friend Function HasCachedMovingText(text As String, font As Font, size As SizeF, dpiScale As Single, deviceGeneration As Integer,
                                        currentQuality As (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode)) As Boolean
        Return Environment.CurrentManagedThreadId = ownerThread AndAlso entries.Count > 0 AndAlso
            IsCurrent(deviceGeneration, currentQuality, Math.Min(MaxTileBytes, GlobalOptions.GpuCacheBudgetBytes)) AndAlso
            entries.ContainsKey(MovingTextKey(text, font, size, dpiScale))
    End Function

    Friend Sub Draw(context As D3D_PaintContext, text As String, font As Font, color As Drawing.Color, bounds As RectangleF,
                    Optional formats As D3D_D2DInterop.TextFormatCache = Nothing,
                    Optional usePrepared As Func(Of Action(Of Byte(), Rectangle), Boolean) = Nothing)
        If Not context.IntersectsDirty(bounds) Then Return
        DrawTiles(context, MovingTextKey(text, font, bounds.Size, context.DpiScale), color, bounds, False,
            Sub(upload)
                If usePrepared Is Nothing OrElse Not usePrepared(upload) Then
                    D3D_MovingText.Rasterize(text, font, bounds.Size, context.DpiScale, True, upload, formats)
                End If
            End Sub)
    End Sub

    Friend Sub DrawRichRow(context As D3D_PaintContext, row As D3D_RichTextRow, x As Single, y As Single, withPixels As Action(Of Action(Of Byte())))
        Dim size = row.Size
        Dim bounds As New RectangleF(x - 1, y - 1, size.Width, size.Height)
        If Not context.IntersectsDirty(bounds) Then Return
        DrawTiles(context, (row.CacheKey, D3D_HdrOutput.VectorColorRevision), Nothing, bounds, True,
            Sub(upload) withPixels(Sub(pixels) upload(pixels, New Rectangle(0, 0, size.Width, size.Height))))
    End Sub

    Private Sub DrawTiles(context As D3D_PaintContext, key As Object, color As Drawing.Color, bounds As RectangleF,
                          colorTile As Boolean, rasterize As Action(Of Action(Of Byte(), Rectangle)))
        Dim currentQuality = D3D_MovingText.Quality()
        Dim budget = Math.Min(MaxTileBytes, GlobalOptions.GpuCacheBudgetBytes)
        If Not IsCurrent(context.DeviceGeneration, currentQuality, budget) Then
            Clear()
            generation = context.DeviceGeneration
            quality = currentQuality
        End If
        Dim dc = context.DeviceContext
        Dim tiles As List(Of Tile) = Nothing
        Dim retained = entries.TryGetValue(key, tiles)
        If Not retained Then
            tiles = New List(Of Tile)()
            Try
                Dim size As Long = 0
                rasterize(
                    Sub(pixels, area)
                        Dim pin = GCHandle.Alloc(pixels, GCHandleType.Pinned)
                        Try
                            Dim bitmapFormat = If(colorTile, Format.B8G8R8A8_UNorm, Format.A8_UNorm)
                            Dim stride = area.Width * If(colorTile, 4, 1)
                            Dim props As New BitmapProperties1(New PixelFormat(bitmapFormat, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.None)
                            Dim bitmap = dc.CreateBitmap(New SizeI(area.Width, area.Height), pin.AddrOfPinnedObject(), CUInt(stride), props)
                            tiles.Add(New Tile With {.Bounds = area, .Bitmap = bitmap})
                            size += CLng(stride) * area.Height
                        Finally
                            pin.Free()
                        End Try
                    End Sub)
                If budget > 0 AndAlso size <= budget Then
                    If entries.Count >= 512 OrElse bytes + size > budget Then Clear()
                    entries.Add(key, tiles)
                    Threading.Interlocked.Add(bytes, size)
                    retained = True
                End If
            Catch
                Release(tiles)
                Throw
            End Try
        End If

        If retained Then lastUse = D3D_GpuCache.NextTick()
        Dim oldMode = dc.AntialiasMode
        Try
            If colorTile Then
                For Each tile In tiles
                    dc.DrawImage(tile.Bitmap, New System.Numerics.Vector2(bounds.X, bounds.Y),
                                 D3D_PaintContext.ToRawRect(tile.Bounds), InterpolationMode.Linear, CompositeMode.SourceOver)
                Next
                Return
            End If
            Dim brush = If(context.UseLinearColors,
                context.Compositor.BrushCache.GetLinearSolidBrush(dc, color, generation),
                context.Compositor.BrushCache.GetSolidBrush(dc, color, generation))
            Using context.PushClip(bounds)
                dc.AntialiasMode = AntialiasMode.Aliased
                For Each tile In tiles
                    Dim dest As New RectangleF(bounds.X + tile.Bounds.X, bounds.Y + tile.Bounds.Y, tile.Bounds.Width, tile.Bounds.Height)
                    dc.FillOpacityMask(tile.Bitmap, brush, D3D_PaintContext.ToRawRect(dest), Nothing)
                Next
            End Using
        Finally
            dc.AntialiasMode = oldMode
            If Not retained Then Release(tiles)
        End Try
    End Sub
End Class
