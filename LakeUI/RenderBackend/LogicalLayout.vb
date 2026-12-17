''' <summary>控件的逻辑布局。保留未舍入的设计值，仅在提交到 WinForms 时取整。</summary>
Public NotInheritable Class LogicalLayout
    Friend ReadOnly Owner As Control
    Friend Zoom As Single = 1
    Friend Dpi As Integer = 96
    Friend Registered As Boolean
    Friend Chrome As Action(Of Single, Single)
    Friend DialogLayout As Action(Of Single)
    Friend FullScreenBounds As Func(Of Rectangle)
    Friend PendingRestore As Boolean
    Friend PendingDpi As Boolean
    Private checkDpiLayout As Boolean
    Friend WindowDpi As Integer
    Friend PreviousFont As Font
    Friend ReadOnly ThreadId As Integer = Environment.CurrentManagedThreadId

    Friend Sub New(control As Control)
        Owner = control
    End Sub

    Public ReadOnly Property Scale As Single
        Get
            Return Zoom * (Dpi / 96.0F)
        End Get
    End Property

    ' 外部 Dock、Anchor、AutoSize 和原生 SetBounds 可以改变某一轴。
    ' 只在该轴的实际像素发生变化时才重新取样，防止反复缩放累积舍入误差。
    Private Structure Metric
        Private design As Double
        Friend Function Read(pixels As Integer, factor As Single) As Integer
            If Project(factor) <> pixels Then design = pixels / CDbl(factor)
            Return CInt(design)
        End Function
        Friend Function SetValue(value As Integer, factor As Single) As Integer
            design = value
            Return Project(factor)
        End Function
        Friend Function Project(factor As Single) As Integer
            Return CInt(Math.Round(design * factor, MidpointRounding.AwayFromZero))
        End Function
    End Structure

    Private Structure LayoutMetrics
        Public x, y, w, h, cw, ch, minW, minH, maxW, maxH As Metric
        Public pl, pt, pr, pb, ml, mt, mr, mb As Metric

        Public Function Minimum(s As Single) As Size
            Return New Size(minW.Project(s), minH.Project(s))
        End Function
        Public Function Maximum(s As Single) As Size
            Return New Size(maxW.Project(s), maxH.Project(s))
        End Function
        Public Function Inner(s As Single) As Padding
            Return New Padding(pl.Project(s), pt.Project(s), pr.Project(s), pb.Project(s))
        End Function
        Public Function Outer(s As Single) As Padding
            Return New Padding(ml.Project(s), mt.Project(s), mr.Project(s), mb.Project(s))
        End Function
        Public Function Bounds(s As Single) As Rectangle
            Return New Rectangle(x.Project(s), y.Project(s), w.Project(s), h.Project(s))
        End Function
    End Structure
    Private metrics As LayoutMetrics

    Public Property Width As Integer
        Get
            Return metrics.w.Read(Owner.Width, Scale)
        End Get
        Set(value As Integer)
            Owner.Width = metrics.w.SetValue(value, Scale)
        End Set
    End Property
    Public Property Height As Integer
        Get
            Return metrics.h.Read(Owner.Height, Scale)
        End Get
        Set(value As Integer)
            Owner.Height = metrics.h.SetValue(value, Scale)
        End Set
    End Property
    Public Property Left As Integer
        Get
            Return metrics.x.Read(Owner.Left, Scale)
        End Get
        Set(value As Integer)
            Owner.Left = metrics.x.SetValue(value, Scale)
        End Set
    End Property
    Public Property Top As Integer
        Get
            Return metrics.y.Read(Owner.Top, Scale)
        End Get
        Set(value As Integer)
            Owner.Top = metrics.y.SetValue(value, Scale)
        End Set
    End Property
    Public ReadOnly Property Right As Integer
        Get
            Return Left + Width
        End Get
    End Property
    Public ReadOnly Property Bottom As Integer
        Get
            Return Top + Height
        End Get
    End Property
    Public Property Bounds As Rectangle
        Get
            Return New Rectangle(Location, Size)
        End Get
        Set(value As Rectangle)
            SetBounds(value.X, value.Y, value.Width, value.Height)
        End Set
    End Property
    Public Property Location As Point
        Get
            Return New Point(Left, Top)
        End Get
        Set(value As Point)
            Owner.Location = New Point(metrics.x.SetValue(value.X, Scale), metrics.y.SetValue(value.Y, Scale))
        End Set
    End Property
    Public Sub SetBounds(left As Integer, top As Integer, width As Integer, height As Integer, Optional specified As BoundsSpecified = BoundsSpecified.All)
        Dim b = Owner.Bounds
        If (specified And BoundsSpecified.X) <> 0 Then b.X = metrics.x.SetValue(left, Scale)
        If (specified And BoundsSpecified.Y) <> 0 Then b.Y = metrics.y.SetValue(top, Scale)
        If (specified And BoundsSpecified.Width) <> 0 Then b.Width = metrics.w.SetValue(width, Scale)
        If (specified And BoundsSpecified.Height) <> 0 Then b.Height = metrics.h.SetValue(height, Scale)
        Owner.SetBounds(b.X, b.Y, b.Width, b.Height, specified)
    End Sub
    Public Property Size As Size
        Get
            Dim v = Owner.Size
            Return New Size(metrics.w.Read(v.Width, Scale), metrics.h.Read(v.Height, Scale))
        End Get
        Set(value As Size)
            Owner.Size = New Size(metrics.w.SetValue(value.Width, Scale), metrics.h.SetValue(value.Height, Scale))
        End Set
    End Property
    Public Property ClientSize As Size
        Get
            Dim v = Owner.ClientSize
            Return New Size(metrics.cw.Read(v.Width, Scale), metrics.ch.Read(v.Height, Scale))
        End Get
        Set(value As Size)
            Owner.ClientSize = New Size(metrics.cw.SetValue(value.Width, Scale), metrics.ch.SetValue(value.Height, Scale))
        End Set
    End Property
    Public Property MinimumSize As Size
        Get
            Dim v = Owner.MinimumSize
            Return New Size(metrics.minW.Read(v.Width, Scale), metrics.minH.Read(v.Height, Scale))
        End Get
        Set(value As Size)
            Owner.MinimumSize = New Size(metrics.minW.SetValue(value.Width, Scale), metrics.minH.SetValue(value.Height, Scale))
        End Set
    End Property
    Public Property MaximumSize As Size
        Get
            Dim v = Owner.MaximumSize
            Return New Size(metrics.maxW.Read(v.Width, Scale), metrics.maxH.Read(v.Height, Scale))
        End Get
        Set(value As Size)
            Owner.MaximumSize = New Size(metrics.maxW.SetValue(value.Width, Scale), metrics.maxH.SetValue(value.Height, Scale))
        End Set
    End Property
    Public Property Padding As Padding
        Get
            Dim v = Owner.Padding
            Return New Padding(metrics.pl.Read(v.Left, Scale), metrics.pt.Read(v.Top, Scale), metrics.pr.Read(v.Right, Scale), metrics.pb.Read(v.Bottom, Scale))
        End Get
        Set(value As Padding)
            Owner.Padding = New Padding(metrics.pl.SetValue(value.Left, Scale), metrics.pt.SetValue(value.Top, Scale), metrics.pr.SetValue(value.Right, Scale), metrics.pb.SetValue(value.Bottom, Scale))
        End Set
    End Property
    Public Property Margin As Padding
        Get
            Dim v = Owner.Margin
            Return New Padding(metrics.ml.Read(v.Left, Scale), metrics.mt.Read(v.Top, Scale), metrics.mr.Read(v.Right, Scale), metrics.mb.Read(v.Bottom, Scale))
        End Get
        Set(value As Padding)
            Owner.Margin = New Padding(metrics.ml.SetValue(value.Left, Scale), metrics.mt.SetValue(value.Top, Scale), metrics.mr.SetValue(value.Right, Scale), metrics.mb.SetValue(value.Bottom, Scale))
        End Set
    End Property

    Friend Sub Capture()
        Dim form = TryCast(Owner, Form)
        If Not PendingRestore Then
            Dim fullScreen = If(FullScreenBounds Is Nothing, Rectangle.Empty, FullScreenBounds.Invoke())
            If form IsNot Nothing AndAlso form.TopLevel AndAlso (form.WindowState <> FormWindowState.Normal OrElse Not fullScreen.IsEmpty) Then
                Dim restore = If(fullScreen.IsEmpty, form.RestoreBounds, fullScreen)
                metrics.w.Read(restore.Width, Scale)
                metrics.h.Read(restore.Height, Scale)
                PendingRestore = True
            Else
                Dim current = Bounds
                Dim client = ClientSize
            End If
        End If
        Dim minimum = MinimumSize
        Dim maximum = MaximumSize
        Dim inner = Padding
        Dim outer = Margin
    End Sub

    Friend Sub PrepareDpiChange()
        checkDpiLayout = False
        If Not TypeOf Owner Is IUIScaleAware Then Return
        ' 嵌入的 Form 即使已经有句柄，也可能仍使用上一个显示器的 DPI。
        If Owner.IsHandleCreated AndAlso Application.HighDpiMode = HighDpiMode.PerMonitorV2 Then
            Dim page = Owner.FindForm()
            If page Is Nothing OrElse page.TopLevel OrElse page.AutoScaleMode <> AutoScaleMode.Dpi Then Return
        End If
        Capture()
        checkDpiLayout = True
    End Sub

    Friend Sub CompleteDpiChange(deviceDpi As Integer)
        ' 系统缩放完成后保留 WinForms 的取整、锚点、停靠及应用在 DpiChanged 中的布局。
        Dim previous = Scale
        Dim checkLayout = checkDpiLayout AndAlso Dpi <> deviceDpi
        checkDpiLayout = False
        If checkLayout Then
            ' 页面可能只完成了部分停靠布局，逐项比较旧像素，只补偿未变的值。
            Apply(Zoom, deviceDpi, onlyUnchanged:=True)
            Return
        End If
        ' 用户倍率以 WinForms 本次布局的实际像素为基准，不沿用上一个显示器的取整结果。
        If Not PendingRestore Then metrics = Nothing
        Dpi = deviceDpi
        Chrome?.Invoke(previous, Scale)
    End Sub

    Friend Sub Apply(zoomFactor As Single, deviceDpi As Integer, Optional onlyUnchanged As Boolean = False)
        Dim previous = Scale
        Zoom = zoomFactor
        Dpi = deviceDpi
        Dim s = Scale
        ' 补偿未收到缩放的隐藏控件时，尊重宿主已经设置的约束和边距。
        Dim setMin = Not onlyUnchanged OrElse Owner.MinimumSize = metrics.Minimum(previous)
        Dim setMax = Not onlyUnchanged OrElse Owner.MaximumSize = metrics.Maximum(previous)
        If setMax AndAlso s >= previous Then Owner.MaximumSize = metrics.Maximum(s)
        If setMin Then Owner.MinimumSize = metrics.Minimum(s)
        If setMax AndAlso s < previous Then Owner.MaximumSize = metrics.Maximum(s)
        If Not onlyUnchanged OrElse Owner.Margin = metrics.Outer(previous) Then Owner.Margin = metrics.Outer(s)
        If Chrome Is Nothing AndAlso (Not onlyUnchanged OrElse Owner.Padding = metrics.Inner(previous)) Then Owner.Padding = metrics.Inner(s)
        Dim form = TryCast(Owner, Form)
        If form IsNot Nothing AndAlso form.TopLevel Then
            If Not PendingRestore Then
                If Chrome Is Nothing AndAlso form.FormBorderStyle <> FormBorderStyle.None Then
                    form.ClientSize = New Size(metrics.cw.Project(s), metrics.ch.Project(s))
                Else
                    form.Size = New Size(metrics.w.Project(s), metrics.h.Project(s))
                End If
            End If
            Chrome?.Invoke(previous, s)
        Else
            ' 只设置停靠布局未接管的轴，保留 WinForms 保存的未停靠边界。
            Select Case Owner.Dock
                Case DockStyle.None
                    If Not onlyUnchanged OrElse Owner.Bounds = metrics.Bounds(previous) Then
                        Owner.SetBounds(metrics.x.Project(s), metrics.y.Project(s), metrics.w.Project(s), metrics.h.Project(s))
                    End If
                Case DockStyle.Top, DockStyle.Bottom
                    If Not onlyUnchanged OrElse Owner.Height = metrics.h.Project(previous) Then Owner.Height = metrics.h.Project(s)
                Case DockStyle.Left, DockStyle.Right
                    If Not onlyUnchanged OrElse Owner.Width = metrics.w.Project(previous) Then Owner.Width = metrics.w.Project(s)
            End Select
        End If
    End Sub

    Friend Sub RestoreWindow(sender As Object, e As EventArgs)
        If Not PendingRestore Then Return
        Dim form = DirectCast(Owner, Form)
        If form.WindowState <> FormWindowState.Normal OrElse (FullScreenBounds IsNot Nothing AndAlso Not FullScreenBounds().IsEmpty) Then Return
        PendingRestore = False
        form.Size = New Size(metrics.w.Project(Scale), metrics.h.Project(Scale))
    End Sub
End Class
