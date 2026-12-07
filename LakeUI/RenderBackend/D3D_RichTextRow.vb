Imports System.Buffers
Imports System.Threading

' A row is composed at native resolution onto transparent pixels. Selection, caret and backdrop are drawn separately.
Friend NotInheritable Class D3D_RichTextRow
    Friend Const MaxWidth As Integer = 2046
    Private ReadOnly _segments As New List(Of Segment)
    Private ReadOnly _height As Integer
    Private ReadOnly _dpi As Single
    Private _advance As Single
    Friend ReadOnly CacheKey As New Object()

    Private Structure Segment
        Friend Text As String
        Friend Font As Font
        Friend Color As Drawing.Color
        Friend X As Single
    End Structure

    Friend Sub New(height As Integer, dpi As Single)
        _height = height
        _dpi = dpi
    End Sub

    Friend Sub Add(text As String, font As Font, color As Drawing.Color, advance As Single)
        If color.A = 0 Then Return
        _segments.Add(New Segment With {.Text = text, .Font = font, .Color = color, .X = _advance})
        _advance += advance
    End Sub

    Friend ReadOnly Property Width As Integer
        Get
            ' Space for italic overhangs at the end of the row, plus the filter border.
            Return Math.Max(1, CInt(Math.Ceiling(_advance)) + _height)
        End Get
    End Property

    Friend ReadOnly Property Size As Size
        Get
            Return New Size(Width + 2, _height + 2)
        End Get
    End Property

    Friend Sub WithPixels(cache As CoverageCache, uniformSpacing As Boolean, formats As D3D_D2DInterop.TextFormatCache,
                          upload As Action(Of Byte()), Optional takePrepared As Func(Of String, Font, List(Of (Pixels As Byte(), Bounds As Rectangle))) = Nothing)
        Dim size = Me.Size
        Dim length = size.Width * size.Height * 4
        Dim pixels = ArrayPool(Of Byte).Shared.Rent(length)
        Dim texels = ArrayPool(Of UInteger).Shared.Rent(length \ 4)
        Try
            Array.Clear(texels, 0, length \ 4)
            Dim inks = cache.Inks
            For Each segment In _segments
                Dim masks = cache.GetMasks(segment.Text, segment.Font, _height, _dpi, uniformSpacing, formats, takePrepared)
                Dim ink = inks.GetTable(segment.Color)
                For Each mask In masks
                    BlendMask(texels, size.Width, _height, mask, segment.X, ink, Nothing)
                Next
            Next
            Buffer.BlockCopy(texels, 0, pixels, 0, length)
            upload(pixels)
        Finally
            ArrayPool(Of UInteger).Shared.Return(texels)
            ArrayPool(Of Byte).Shared.Return(pixels)
        End Try
    End Sub

    Friend Shared Function ComposePrepared(size As Size, segments As List(Of (X As Single, Color As Drawing.Color, Masks As List(Of Mask))),
                                           token As CancellationToken) As Byte()
        token.ThrowIfCancellationRequested()
        Dim length = size.Width * size.Height
        Dim texels = ArrayPool(Of UInteger).Shared.Rent(length)
        Try
            Array.Clear(texels, 0, length)
            Dim inks As New Dictionary(Of Integer, UInteger())()
            For Each segment In segments
                token.ThrowIfCancellationRequested()
                Dim key = segment.Color.ToArgb()
                Dim ink As UInteger() = Nothing
                If Not inks.TryGetValue(key, ink) Then
                    ink = InkCache.CreateTable(D3D_HdrOutput.ToRawColor4(segment.Color))
                    inks.Add(key, ink)
                End If
                For Each mask In segment.Masks
                    BlendMask(texels, size.Width, size.Height - 2, mask, segment.X, ink, token)
                Next
            Next
            Dim pixels(length * 4 - 1) As Byte
            Buffer.BlockCopy(texels, 0, pixels, 0, pixels.Length)
            Return pixels
        Finally
            ArrayPool(Of UInteger).Shared.Return(texels)
        End Try
    End Function

    Private Shared Sub BlendMask(pixels As UInteger(), stride As Integer, height As Integer, mask As Mask, x As Single,
                                 ink As UInteger(), cancellation As CancellationToken)
        Dim wholeX = CInt(Math.Floor(x))
        Dim fraction = CInt(Math.Round((x - wholeX) * 256))
        Dim bounds = mask.Bounds
        Dim destX = wholeX + bounds.Left + 1
        For y = Math.Max(0, -bounds.Top) To Math.Min(bounds.Height, height - bounds.Top) - 1
            cancellation.ThrowIfCancellationRequested()
            Dim src = y * bounds.Width
            Dim dst = (y + bounds.Top + 1) * stride + destX
            Dim previous As Integer = 0
            For i = 0 To bounds.Width
                Dim current = If(i < bounds.Width, CInt(mask.Pixels(src + i)), 0)
                ' Match linear sampling at the original fractional X before shifting the whole row on Y.
                Dim coverage = (current * (256 - fraction) + previous * fraction + 128) >> 8
                previous = current
                Dim source = ink(coverage)
                If source <> 0UI AndAlso destX + i > wholeX AndAlso destX + i < stride - 1 Then
                    Dim backdrop = pixels(dst)
                    If backdrop = 0UI OrElse source >> 24 = 255UI Then
                        pixels(dst) = source
                    Else
                        Dim inverse = 255UI - (source >> 24)
                        Dim b = ((backdrop And 255UI) * inverse + 127UI) \ 255UI
                        Dim g = (((backdrop >> 8) And 255UI) * inverse + 127UI) \ 255UI
                        Dim r = (((backdrop >> 16) And 255UI) * inverse + 127UI) \ 255UI
                        Dim a = ((backdrop >> 24) * inverse + 127UI) \ 255UI
                        pixels(dst) = source + (b Or (g << 8) Or (r << 16) Or (a << 24))
                    End If
                End If
                dst += 1
            Next
        Next
    End Sub

    Friend Structure Mask
        Friend Bounds As Rectangle
        Friend Pixels As Byte()
    End Structure

    Friend NotInheritable Class InkCache
        Private ReadOnly _tables As New Dictionary(Of Integer, UInteger())()
        Private _revision As Integer

        Friend Function GetTable(color As Drawing.Color) As UInteger()
            Dim revision = D3D_HdrOutput.VectorColorRevision
            If revision <> _revision Then
                _tables.Clear()
                _revision = revision
            End If
            Dim key = color.ToArgb()
            Dim table As UInteger() = Nothing
            If _tables.TryGetValue(key, table) Then Return table
            table = CreateTable(D3D_HdrOutput.MapColor4(color))
            If _tables.Count >= 128 Then _tables.Clear()
            _tables.Add(key, table)
            Return table
        End Function

        Friend Shared Function CreateTable(mapped As Vortice.Mathematics.Color4) As UInteger()
            Dim blue = CUInt(Math.Round(mapped.B * 255)), green = CUInt(Math.Round(mapped.G * 255)), red = CUInt(Math.Round(mapped.R * 255))
            Dim inkA = CUInt(Math.Round(mapped.A * 255))
            Dim table(255) As UInteger
            For i = 1UI To 255UI
                Dim a = (i * inkA + 127UI) \ 255UI
                table(i) = ((blue * a + 127UI) \ 255UI) Or (((green * a + 127UI) \ 255UI) << 8) Or
                           (((red * a + 127UI) \ 255UI) << 16) Or (a << 24)
            Next
            Return table
        End Function
    End Class

    Friend NotInheritable Class CoverageCache
        Friend ReadOnly Inks As New InkCache()
        Private ReadOnly _masks As New Dictionary(Of (String, Font, Integer, Single, Boolean), List(Of Mask))()
        Private ReadOnly _order As New Queue(Of (String, Font, Integer, Single, Boolean))()
        Private _bytes As Integer
        Private _quality As (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode)

        Friend Function FindMasks(text As String, font As Font, height As Integer, dpi As Single, uniformSpacing As Boolean) As List(Of Mask)
            Dim masks As List(Of Mask) = Nothing
            If _quality.Equals(D3D_MovingText.Quality()) Then _masks.TryGetValue((text, font, height, dpi, uniformSpacing), masks)
            Return masks
        End Function

        Friend Function GetMasks(text As String, font As Font, height As Integer, dpi As Single, uniformSpacing As Boolean,
                                 formats As D3D_D2DInterop.TextFormatCache,
                                 takePrepared As Func(Of String, Font, List(Of (Pixels As Byte(), Bounds As Rectangle)))) As List(Of Mask)
            Dim mode = D3D_MovingText.Quality()
            If Not _quality.Equals(mode) Then
                Clear()
                _quality = mode
            End If
            Dim key = (text, font, height, dpi, uniformSpacing)
            Dim masks As List(Of Mask) = Nothing
            If _masks.TryGetValue(key, masks) Then Return masks
            masks = New List(Of Mask)()
            Dim size = 0
            Dim prepared = takePrepared?.Invoke(text, font)
            If prepared IsNot Nothing Then
                For Each part In prepared
                    masks.Add(New Mask With {.Bounds = part.Bounds, .Pixels = part.Pixels})
                    size += part.Pixels.Length
                Next
            Else
                D3D_MovingText.Rasterize(text, font, New SizeF(Short.MaxValue, height), dpi, uniformSpacing,
                    Sub(pixels, bounds)
                        Dim length = bounds.Width * bounds.Height
                        masks.Add(New Mask With {.Bounds = bounds, .Pixels = pixels.AsSpan(0, length).ToArray()})
                        size += length
                    End Sub, formats, pad:=False)
            End If
            If size > 1024 * 1024 Then Return masks
            While _masks.Count >= 2048 OrElse _bytes + size > 1024 * 1024
                Dim oldest = _order.Dequeue()
                For Each mask In _masks(oldest)
                    _bytes -= mask.Pixels.Length
                Next
                _masks.Remove(oldest)
            End While
            _masks.Add(key, masks)
            _order.Enqueue(key)
            _bytes += size
            Return masks
        End Function

        Friend Sub Clear()
            _masks.Clear()
            _order.Clear()
            _bytes = 0
        End Sub
    End Class
End Class
