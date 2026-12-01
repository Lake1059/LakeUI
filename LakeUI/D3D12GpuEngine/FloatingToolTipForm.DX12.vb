Partial Public NotInheritable Class FloatingToolTipForm
    Implements ID3D12Renderable

    Public Sub RenderGpu12(context As D3D12_PaintContext) Implements ID3D12Renderable.RenderGpu12
        If context Is Nothing OrElse ClientSize.Width <= 0 OrElse ClientSize.Height <= 0 Then Return

        Dim w As Integer = ClientSize.Width
        Dim h As Integer = ClientSize.Height
        Dim bw As Integer = BorderWidth()
        Dim bounds As New RectangleF(0, 0, w, h)
        Dim hasBackdrop As Boolean = _backdrop IsNot Nothing AndAlso _backdrop.Draw12(context, bounds)

        DrawBackground_DX12(context, bw, w, h, Not hasBackdrop)

        Dim textRect = GetTextRectangle()
        Dim layout = GetTipTextLayout(textRect)
        If layout Is Nothing Then Return
        Dim selectionColor = EffectiveSelectionFocusColor()
        Using context.PushClip(textRect)
            For Each rect In GetSelectionRectangles(layout, textRect)
                context.FillRectangle(rect, selectionColor)
            Next
            context.DrawCachedTextLayout(layout, _style.ForeColor, textRect, _layoutRasterKey)
        End Using
    End Sub

    Private Sub DrawBackground_DX12(context As D3D12_PaintContext, bw As Integer, w As Integer, h As Integer, fillBackground As Boolean)
        Dim radius As Single = Math.Min(BorderRadius(), Math.Min(w, h) / 2.0F)
        Dim fillColor As Color = ToolTipFillColor()

        If radius > 0 Then
            Dim outerRect As New RectangleF(0, 0, Math.Max(1, w), Math.Max(1, h))
            Dim half As Single = bw / 2.0F
            Dim innerRect As RectangleF = outerRect
            If bw > 0 Then innerRect.Inflate(-half, -half)
            Dim outerRadius As Single = Math.Min(radius, Math.Min(outerRect.Width, outerRect.Height) / 2.0F)
            Dim innerRadius As Single = Math.Max(0.0F, Math.Min(outerRadius - half, Math.Min(innerRect.Width, innerRect.Height) / 2.0F))
            If fillBackground Then context.FillRoundedRectangle(innerRect, innerRadius, fillColor)
            If bw > 0 AndAlso _style.BorderColor.A > 0 Then context.StrokeRoundedRectangle(outerRect, outerRadius, _style.BorderColor, bw)
            Return
        End If

        If fillBackground Then context.FillRectangle(New RectangleF(0, 0, w, h), fillColor)
        If bw > 0 AndAlso _style.BorderColor.A > 0 Then DrawSquareBorder_DX12(context, w, h, bw)
    End Sub

    Private Sub DrawSquareBorder_DX12(context As D3D12_PaintContext, w As Integer, h As Integer, bw As Integer)
        Dim border As Integer = Math.Min(bw, Math.Min(w, h))
        If border <= 0 Then Return

        context.FillRectangle(New RectangleF(0, 0, w, border), _style.BorderColor)
        If h > border Then context.FillRectangle(New RectangleF(0, h - border, w, border), _style.BorderColor)

        Dim middleHeight As Integer = h - border * 2
        If middleHeight > 0 Then
            context.FillRectangle(New RectangleF(0, border, border, middleHeight), _style.BorderColor)
            If w > border Then context.FillRectangle(New RectangleF(w - border, border, border, middleHeight), _style.BorderColor)
        End If
    End Sub
End Class
