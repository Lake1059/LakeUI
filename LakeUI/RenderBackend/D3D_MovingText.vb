Imports System.Buffers
Imports System.Threading
Imports Vortice.DirectWrite

Friend Module D3D_MovingText
    Friend Const MaxPreparedMaskBytes As Integer = 256 * 1024
    Friend Function Quality() As (GlobalOptions.TextQualityMode, RenderingMode, GridFitMode)
        Return (GlobalOptions.GlobalTextQuality, GlobalOptions.OutlineText.RenderingMode, GlobalOptions.OutlineText.GridFitMode)
    End Function

    Friend Structure FontSnapshot
        Public Face As D3D_D2DInterop.ResolvedTextFont
        Public Pixels As Single
        Public Spacing As (Height As Single, Baseline As Single)

        Friend Sub New(font As Font, dpi As Single, uniform As Boolean)
            Face = D3D_D2DInterop.ResolveTextFont(font)
            Pixels = D3D_D2DInterop.GetDWriteFontSizePx(font, dpi)
            If uniform Then Spacing = D3D_TextMeasureHelper.GetUniformLineSpacing(font, dpi)
        End Sub
    End Structure

    Friend Function Prepare(text As String, size As SizeF, font As FontSnapshot,
                            quality As (GlobalOptions.TextQualityMode, RenderingMode, GridFitMode),
                            Optional pad As Boolean = True,
                            Optional cancellation As CancellationToken = Nothing,
                            Optional captureWidth As Action(Of Single) = Nothing,
                            Optional fitToMeasuredWidth As Boolean = False) As List(Of (Pixels As Byte(), Bounds As Rectangle))
        cancellation.ThrowIfCancellationRequested()
        Dim result As New List(Of (Byte(), Rectangle))()
        Dim remaining = MaxPreparedMaskBytes
        Dim retain As Action(Of Byte(), Rectangle) =
            Sub(pixels, area)
                If cancellation.IsCancellationRequested Then Return
                Dim length = area.Width * area.Height
                If length > remaining Then
                    remaining = -1
                Else
                    remaining -= length
                    result.Add((pixels.AsSpan(0, length).ToArray(), area))
                End If
            End Sub
        Using format = D3D_D2DInterop.CreateTextFormat(font.Face, font.Pixels)
            format.WordWrapping = WordWrapping.NoWrap
            format.ParagraphAlignment = ParagraphAlignment.Center
            If font.Spacing.Height > 0 Then format.SetLineSpacing(LineSpacingMethod.Uniform, font.Spacing.Height, font.Spacing.Baseline)
            Using layout = D3D_D2DInterop.GetDWriteFactory().CreateTextLayout(text, format, size.Width, size.Height),
                  renderer As New D3D12_GlyphRenderer(If(pad,
                      Sub(pixels, bounds)
                          If Not cancellation.IsCancellationRequested Then UploadPadded(pixels, bounds, retain)
                      End Sub, retain), quality)
                cancellation.ThrowIfCancellationRequested()
                If captureWidth IsNot Nothing OrElse fitToMeasuredWidth Then
                    Dim width = layout.Metrics.WidthIncludingTrailingWhitespace
                    captureWidth?.Invoke(width)
                    If fitToMeasuredWidth Then layout.MaxWidth = Math.Max(1.0F, CSng(Math.Ceiling(width)))
                End If
                layout.Draw(renderer, 0, 0)
            End Using
        End Using
        cancellation.ThrowIfCancellationRequested()
        Return If(remaining >= 0, result, Nothing)
    End Function

    Friend Sub Rasterize(text As String, font As Font, size As SizeF, dpiScale As Single, uniformSpacing As Boolean,
                         upload As Action(Of Byte(), Rectangle), Optional formats As D3D_D2DInterop.TextFormatCache = Nothing,
                         Optional pad As Boolean = True)
        ' Rasterize once at 1x, with no position or backdrop in the cache key.
        Dim format = If(formats?.Get(font, D3D_D2DInterop.GetDWriteFontSizePx(font, dpiScale),
                                     TextAlignment.Leading, ParagraphAlignment.Center, False, False),
                        D3D_TextMeasureHelper.CreateDWriteTextFormat(font, dpiScale))
        Try
            format.WordWrapping = Vortice.DirectWrite.WordWrapping.NoWrap
            format.ParagraphAlignment = ParagraphAlignment.Center
            If uniformSpacing Then D3D_TextMeasureHelper.ApplyUniformLineSpacing(format, font, dpiScale)
            Using layout = D3D_D2DInterop.GetDWriteFactory().CreateTextLayout(text, format, size.Width, size.Height),
                  renderer As New D3D12_GlyphRenderer(If(pad, Sub(pixels, bounds) UploadPadded(pixels, bounds, upload), upload))
                ' Set spacing on the layout so a shared format never leaks it to another backend.
                If Not uniformSpacing Then layout.SetLineSpacing(LineSpacingMethod.Default, 0, 0)
                layout.Draw(renderer, 0, 0)
            End Using
        Finally
            If formats Is Nothing Then format.Dispose()
        End Try
    End Sub

    Private Sub UploadPadded(pixels As Byte(), bounds As Rectangle, upload As Action(Of Byte(), Rectangle))
        ' The transparent border isolates adjacent atlas entries during fractional linear sampling.
        ' Split very wide runs into device-safe strips with matching neighbor texels at each join.
        Const tileWidth As Integer = 2046
        Dim left As Integer = 0
        While left < bounds.Width
            Dim width = Math.Min(tileWidth, bounds.Width - left)
            Dim paddedWidth = width + 2
            Dim height = bounds.Height + 2
            Dim buffer = ArrayPool(Of Byte).Shared.Rent(paddedWidth * height)
            Try
                Array.Clear(buffer, 0, paddedWidth * height)
                Dim hasLeft = If(left > 0, 1, 0)
                Dim hasRight = If(left + width < bounds.Width, 1, 0)
                For row = 0 To bounds.Height - 1
                    Array.Copy(pixels, row * bounds.Width + left - hasLeft,
                               buffer, (row + 1) * paddedWidth + 1 - hasLeft, width + hasLeft + hasRight)
                Next
                upload(buffer, New Rectangle(bounds.X + left - 1, bounds.Y - 1, paddedWidth, height))
            Finally
                ArrayPool(Of Byte).Shared.Return(buffer)
            End Try
            left += width
        End While
    End Sub
End Module
