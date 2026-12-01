Friend Module ProgressRingRenderer12
    Friend Sub RenderWin11(context As D3D12_PaintContext, drawingArea As RectangleF, color As Color, strokeWidth As Single,
                           isAnimating As Boolean, elapsedMilliseconds As Double, designMode As Boolean, animationDuration As Integer)
        Dim frame = ProgressRingRenderer.SampleFrame(drawingArea, strokeWidth, isAnimating, elapsedMilliseconds, designMode, animationDuration, False)
        DrawFrame(context, frame, color)
    End Sub

    Friend Sub DrawFrame(context As D3D12_PaintContext, frame As ProgressRingRenderer.RingFrame, color As Color)
        If context Is Nothing OrElse frame.IsEmpty OrElse color.A = 0 Then Return
        If frame.SweepAngle > 0 Then
            context.DrawArc(frame.Orbit, frame.Thickness, frame.StartAngle, frame.SweepAngle, color)
        Else
            Dim pointRadius = frame.Thickness / 2.0F
            For i = 0 To 4
                Dim point = frame.DotCenter(i)
                context.FillEllipse(New RectangleF(point.X - pointRadius, point.Y - pointRadius, frame.Thickness, frame.Thickness), color)
            Next
        End If
    End Sub
End Module
