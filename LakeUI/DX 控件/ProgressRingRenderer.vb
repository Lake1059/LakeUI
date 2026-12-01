Imports System.Drawing
Imports System.Numerics
Imports Vortice.Direct2D1

''' <summary>
''' ProgressRing 与 AgentDialogueList 共用的不确定进度动画绘制核心。
''' 同时提供 Win11 弧线和 Win10 五点追逐两种样式；该模块只接收当前帧上下文
''' 和纯绘制参数，不持有控件状态或动画计时器。
''' </summary>
Friend Module ProgressRingRenderer
    Friend Structure RingFrame
        Public ReadOnly Orbit As RectangleF
        Public ReadOnly Thickness As Single
        Public ReadOnly StartAngle As Single
        Public ReadOnly SweepAngle As Single
        Public ReadOnly DotPhase As Double

        Public Sub New(orbit As RectangleF, thickness As Single, startAngle As Single, sweepAngle As Single)
            Me.Orbit = orbit
            Me.Thickness = thickness
            Me.StartAngle = startAngle
            Me.SweepAngle = sweepAngle
        End Sub

        Public Sub New(orbit As RectangleF, thickness As Single, dotPhase As Double)
            Me.Orbit = orbit
            Me.Thickness = thickness
            Me.DotPhase = dotPhase
        End Sub

        Friend ReadOnly Property IsEmpty As Boolean
            Get
                Return Orbit.Width <= 0
            End Get
        End Property

        Friend Function DotCenter(index As Integer) As PointF
            Const phaseSpan As Double = 0.25
            Const amplitude As Double = 0.75
            Dim phase = (DotPhase + index * phaseSpan / 4.0) Mod 1.0
            Dim angle = (720.0 * phase - (180.0 * amplitude / Math.PI) * Math.Sin(4.0 * Math.PI * phase) - 90.0) * Math.PI / 180.0
            Dim direction = Math.SinCos(angle)
            Dim radius = Orbit.Width / 2.0F
            Return New PointF(Orbit.X + radius + CSng(direction.Cos) * radius, Orbit.Y + radius + CSng(direction.Sin) * radius)
        End Function

        Friend Function DirtyBounds() As Rectangle
            If IsEmpty Then Return Rectangle.Empty
            Dim left As Single, top As Single, right As Single, bottom As Single
            If SweepAngle > 0 Then
                Dim radius = Orbit.Width / 2.0F
                Dim cx = Orbit.Left + radius
                Dim cy = Orbit.Top + radius
                Dim start = Math.SinCos(StartAngle * Math.PI / 180.0)
                Dim finish = Math.SinCos((StartAngle + SweepAngle) * Math.PI / 180.0)
                left = cx + CSng(Math.Min(start.Cos, finish.Cos)) * radius
                right = cx + CSng(Math.Max(start.Cos, finish.Cos)) * radius
                top = cy + CSng(Math.Min(start.Sin, finish.Sin)) * radius
                bottom = cy + CSng(Math.Max(start.Sin, finish.Sin)) * radius
                If ContainsAngle(0) Then right = Orbit.Right
                If ContainsAngle(90) Then bottom = Orbit.Bottom
                If ContainsAngle(180) Then left = Orbit.Left
                If ContainsAngle(270) Then top = Orbit.Top
            Else
                Dim first = DotCenter(0)
                left = first.X
                right = first.X
                top = first.Y
                bottom = first.Y
                For i = 1 To 4
                    Dim point = DotCenter(i)
                    left = Math.Min(left, point.X)
                    right = Math.Max(right, point.X)
                    top = Math.Min(top, point.Y)
                    bottom = Math.Max(bottom, point.Y)
                Next
            End If
            ' Include round caps and anti-alias coverage before rounding outward.
            Dim margin = Thickness / 2.0F + 2.0F
            Return Rectangle.FromLTRB(CInt(Math.Floor(left - margin)), CInt(Math.Floor(top - margin)),
                                      CInt(Math.Ceiling(right + margin)), CInt(Math.Ceiling(bottom + margin)))
        End Function

        Private Function ContainsAngle(angle As Single) As Boolean
            Dim offset = (angle - StartAngle) Mod 360.0F
            If offset < 0 Then offset += 360.0F
            Return offset <= SweepAngle
        End Function
    End Structure

    Friend Function SampleFrame(drawingArea As RectangleF, thickness As Single, isAnimating As Boolean,
                                elapsedMilliseconds As Double, designMode As Boolean, animationDuration As Integer,
                                useDots As Boolean) As RingFrame
        Dim radius = Math.Min(drawingArea.Width, drawingArea.Height) / 2.0F - 1.0F
        Dim minimumThickness = If(useDots, 1.0F, 0.5F)
        Dim width = Math.Max(minimumThickness, thickness)
        If width >= radius Then width = radius - 1.0F
        If width < minimumThickness Then Return Nothing
        Dim orbitRadius = radius - width / 2.0F
        If orbitRadius < 1.0F Then Return Nothing
        Dim orbit As New RectangleF(drawingArea.X + drawingArea.Width / 2.0F - orbitRadius,
                                    drawingArea.Y + drawingArea.Height / 2.0F - orbitRadius,
                                    orbitRadius * 2.0F, orbitRadius * 2.0F)
        If useDots Then Return New RingFrame(orbit, width, GetAnimationProgress(isAnimating, elapsedMilliseconds, designMode, animationDuration))

        Const minArc As Single = 15.0F
        Const maxArc As Single = 260.0F
        Const baseRotation As Single = 535.0F
        Const sweepRange As Single = maxArc - minArc
        Const totalPerCycle As Single = baseRotation + sweepRange

        Dim n As Single
        Dim t As Single
        If designMode Then
            n = 0.0F
            t = 0.15F
        ElseIf Not isAnimating Then
            n = 0.0F
            t = 0.0F
        Else
            Dim duration = CDbl(Math.Max(100, animationDuration))
            Dim cycles = elapsedMilliseconds / duration
            Dim reduced = cycles Mod 6.0
            n = CSng(Math.Floor(reduced))
            t = CSng(reduced - Math.Floor(reduced))
        End If

        Dim sweepAngle As Single
        Dim sweepOffset As Single = 0.0F
        If t < 0.5F Then
            sweepAngle = minArc + sweepRange * EaseInOut(t * 2.0F)
        Else
            sweepAngle = maxArc - sweepRange * EaseInOut((t - 0.5F) * 2.0F)
            sweepOffset = maxArc - sweepAngle
        End If

        Return New RingFrame(orbit, width, n * totalPerCycle + baseRotation * t + sweepOffset - 90.0F, sweepAngle)
    End Function

    Friend Sub RenderWin11(context As D3D_PaintContext, drawingArea As RectangleF, color As Color, strokeWidth As Single,
                           isAnimating As Boolean, elapsedMilliseconds As Double, designMode As Boolean, animationDuration As Integer)
        DrawFrame(context, SampleFrame(drawingArea, strokeWidth, isAnimating, elapsedMilliseconds, designMode, animationDuration, False), color)
    End Sub

    Friend Sub DrawFrame(context As D3D_PaintContext, frame As RingFrame, color As Color)
        If context Is Nothing OrElse frame.IsEmpty OrElse color.A = 0 Then Return
        Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, color, context.DeviceGeneration)
        If frame.SweepAngle > 0 Then
            Using geometry = CreateArcGeometry(frame.Orbit, frame.StartAngle, frame.SweepAngle)
                context.DeviceContext.DrawGeometry(geometry, brush, frame.Thickness, D3D_D2DInterop.GetRoundStrokeStyle())
            End Using
        Else
            Dim pointRadius = frame.Thickness / 2.0F
            For i = 0 To 4
                Dim point = frame.DotCenter(i)
                context.DeviceContext.FillEllipse(New Ellipse(New Vector2(point.X, point.Y), pointRadius, pointRadius), brush)
            Next
        End If
    End Sub

    Private Function CreateArcGeometry(rect As RectangleF, startAngle As Single,
                                       sweepAngle As Single) As ID2D1PathGeometry
        Dim rx = rect.Width / 2.0F
        Dim ry = rect.Height / 2.0F
        Dim cx = rect.X + rx
        Dim cy = rect.Y + ry
        Dim startRadians = startAngle * Math.PI / 180.0
        Dim endRadians = (startAngle + sweepAngle) * Math.PI / 180.0
        Dim startPoint As New Vector2(cx + CSng(Math.Cos(startRadians)) * rx,
                                      cy + CSng(Math.Sin(startRadians)) * ry)
        Dim endPoint As New Vector2(cx + CSng(Math.Cos(endRadians)) * rx,
                                    cy + CSng(Math.Sin(endRadians)) * ry)

        Dim path = D3D_RenderCore.DeviceManager.D2DFactory.CreatePathGeometry()
        Dim sink = path.Open()
        Try
            sink.BeginFigure(startPoint, FigureBegin.Hollow)
            sink.AddArc(New ArcSegment With {
                .Point = endPoint,
                .Size = New Vortice.Mathematics.Size(rx, ry),
                .RotationAngle = 0,
                .SweepDirection = SweepDirection.Clockwise,
                .ArcSize = If(sweepAngle > 180.0F, ArcSize.Large, ArcSize.Small)})
            sink.EndFigure(FigureEnd.Open)
            sink.Close()
        Finally
            sink.Dispose()
        End Try
        Return path
    End Function

    Private Function EaseInOut(t As Single) As Single
        If t < 0.5F Then Return 4.0F * t * t * t
        Return 1.0F - CSng(Math.Pow(-2.0 * t + 2.0, 3) / 2.0)
    End Function

    Private Function GetAnimationProgress(isAnimating As Boolean,
                                          elapsedMilliseconds As Double,
                                          designMode As Boolean,
                                          animationDuration As Integer) As Double
        If designMode Then Return 0.15
        If Not isAnimating Then Return 0.0
        Dim duration = CDbl(Math.Max(100, animationDuration))
        Return (elapsedMilliseconds Mod duration) / duration
    End Function
End Module
