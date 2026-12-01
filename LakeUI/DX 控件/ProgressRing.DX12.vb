Partial Public Class ProgressRing
    Implements ID3D12Renderable
    Public Sub RenderGpu12(context As D3D12_PaintContext) Implements ID3D12Renderable.RenderGpu12
        If context Is Nothing OrElse Me.Width < 1 OrElse Me.Height < 1 Then Return

        If _backgroundSource IsNot Nothing Then
            context.DrawBackgroundSource(_backgroundSource, ClientRectangle)
        ElseIf MyBase.BackColor.A > 0 Then
            context.FillRectangle(New RectangleF(0, 0, Me.Width, Me.Height), MyBase.BackColor)
        End If

        ProgressRingRenderer12.DrawFrame(context, GetRingFrame(), 圆弧颜色)

        If Not Enabled AndAlso 禁用时遮罩颜色.A > 0 Then
            context.FillEllipse(New RectangleF(0.5F, 0.5F, Width - 1, Height - 1), 禁用时遮罩颜色)
        End If
    End Sub
End Class
