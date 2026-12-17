Imports System.ComponentModel
Imports System.Runtime.CompilerServices
Imports System.Threading

Partial Public Class GlobalOptions
    Private Shared _uiScale As Single = 1.0F

    ''' <summary>运行时界面倍率，与每个窗口的系统 DPI 相乘。默认 1，允许 0.25 到 8。在 UI 线程设置。</summary>
    Public Shared Property UIScale As Single
        Get
            Return Volatile.Read(_uiScale)
        End Get
        Set(value As Single)
            If Not Single.IsFinite(value) OrElse value < 0.25F OrElse value > 8 Then Throw New ArgumentOutOfRangeException(NameOf(value))
            If Interlocked.Exchange(_uiScale, value) = value Then Return
            D3D_UIScale.RefreshAll()
            RaiseEvent UIScaleChanged(Nothing, EventArgs.Empty)
        End Set
    End Property

    Public Shared Event UIScaleChanged As EventHandler

    ''' <summary>以逻辑单位读写 WinForms 控件或窗口的尺寸。LakeUI 控件已直接提供同名逻辑属性。</summary>
    Public Shared Function LayoutOf(control As Control) As LogicalLayout
        ArgumentNullException.ThrowIfNull(control)
        D3D_UIScale.Register(control)
        Return D3D_UIScale.Layout(control)
    End Function
End Class

Friend Module D3D_UIScale
    Private ReadOnly layouts As New ConditionalWeakTable(Of Control, LogicalLayout)()
    <ThreadStatic> Private updating As Boolean
    <ThreadStatic> Private repeatUpdate As Boolean

    Friend ReadOnly Property IsUpdating As Boolean
        Get
            Return updating
        End Get
    End Property

    Friend Function Layout(control As Control) As LogicalLayout
        Return layouts.GetValue(control, Function(c) New LogicalLayout(c))
    End Function

    Friend Sub Register(control As Control)
        If LicenseManager.UsageMode = LicenseUsageMode.Designtime Then Return
        Dim info = Layout(control)
        If info.Registered Then Return
        info.Registered = True
        If TypeOf control Is IUIScaleAware Then
            ' 等宿主完成 WinForms 自动缩放后再应用用户倍率，确保延迟创建的页与已打开的页使用同一基准。
            AddHandler control.DpiChangedBeforeParent, AddressOf BeforeDpiChange
        End If
        AddHandler control.ParentChanged, AddressOf FindHost
        AddHandler control.HandleCreated, AddressOf FindHost
        Dim form = TryCast(control, Form)
        If form IsNot Nothing Then
            AddHandler form.DpiChanged, AddressOf WindowDpiChanged
            AddHandler form.HandleDestroyed, Sub() info.WindowDpi = 0
            AddHandler form.Resize, AddressOf info.RestoreWindow
        End If
    End Sub

    ' 消息框按当前比例自行测量，首次挂载时不能再对整窗乘一次倍率。
    Friend Function RegisterPixelDialog(form As Form, relayout As Action(Of Single), Optional dpiSource As Control = Nothing) As Single
        Register(form)
        Dim info = Layout(form)
        info.Zoom = GlobalOptions.UIScale
        info.Dpi = D3D_D2DInterop.GetCurrentDpi(If(dpiSource, form))
        info.DialogLayout = relayout
        Return info.Scale
    End Function

    Private Function RootOf(c As Control) As Control
        While c.Parent IsNot Nothing
            c = c.Parent
        End While
        Return c
    End Function

    ' 对于已经完成 WinForms 自动布局的控件树，当前像素就是该 DPI 的基准。
    Private Sub AdoptNativeDpi(control As Control, dpi As Integer)
        Layout(control).Dpi = dpi
        If Not control.HasChildren Then Return
        For Each child As Control In control.Controls
            AdoptNativeDpi(child, dpi)
        Next
    End Sub

    Private Sub FindHost(sender As Object, e As EventArgs)
        Dim c = DirectCast(sender, Control)
        Dim root = RootOf(c)
        If root IsNot c Then Register(root)
        Dim state = Layout(root)
        ' 对话框已按 SC 计算按钮和输入框的像素边界。挂载时只继承基准，不能再缩放一次。
        If c IsNot root AndAlso state.DialogLayout IsNot Nothing Then
            Dim child = Layout(c)
            child.Dpi = state.Dpi
            child.Zoom = state.Zoom
            Return
        End If
        If Not root.IsHandleCreated OrElse updating OrElse state.PendingDpi Then Return
        Dim dpi = D3D_D2DInterop.GetCurrentDpi(root)
        If state.DialogLayout IsNot Nothing Then
            If state.Dpi <> dpi OrElse state.Zoom <> GlobalOptions.UIScale Then ApplyTree(root, dpi, False)
            Return
        End If
        If state.Dpi <> dpi Then
            ' 首次显示时 WinForms 已处理系统 DPI。先接收这个基准，再应用预设的用户倍率。
            AdoptNativeDpi(root, dpi)
        ElseIf c IsNot root AndAlso TypeOf c Is ContainerControl AndAlso Not c.IsHandleCreated Then
            ' 延迟创建的嵌入窗体通常在 ParentChanged 之前已完成 InitializeComponent 和自动缩放。
            ' 仅接收 WinForms 已提交的 DPI，裸控件仍需由宿主补齐比例。
            Dim page = DirectCast(c, ContainerControl)
            If page.AutoScaleMode = AutoScaleMode.Dpi AndAlso page.AutoScaleDimensions = page.CurrentAutoScaleDimensions Then
                Dim nativeDpi = CInt(page.AutoScaleDimensions.Width)
                If nativeDpi > 0 AndAlso Layout(c).Dpi <> nativeDpi Then AdoptNativeDpi(c, nativeDpi)
            End If
        End If
        If state.Zoom <> GlobalOptions.UIScale Then
            ApplyTree(root, dpi, False)
        ElseIf c IsNot root AndAlso (Layout(c).Dpi <> dpi OrElse Layout(c).Zoom <> state.Zoom) Then
            ' 宿主完成布局后动态加入的控件需要继承其当前比例。
            ApplyTree(c, dpi, False)
        End If
    End Sub

    Friend Function GetWindowDpi(form As Form) As Integer
        Dim info As LogicalLayout = Nothing
        If layouts.TryGetValue(form, info) Then Return info.WindowDpi
        Return 0
    End Function

    Friend Sub RefreshAll()
        If updating Then
            repeatUpdate = True
            Return
        End If
        Do
            repeatUpdate = False
            Dim roots As New HashSet(Of Control)()
            For Each pair In layouts
                Dim c = pair.Key
                If c.IsDisposed OrElse c.Disposing OrElse Not pair.Value.Registered Then Continue For
                If pair.Value.ThreadId <> Environment.CurrentManagedThreadId Then
                    If TypeOf c Is Form AndAlso c.IsHandleCreated AndAlso DirectCast(c, Form).TopLevel Then
                        Dim window = c
                        Try
                            window.BeginInvoke(Sub() RefreshWindow(window))
                        Catch ex As InvalidOperationException When window.IsDisposed OrElse Not window.IsHandleCreated
                        End Try
                    End If
                    Continue For
                End If
                roots.Add(RootOf(c))
            Next
            For Each root In roots
                RefreshWindow(root)
            Next
        Loop While repeatUpdate
    End Sub

    Private Sub RefreshWindow(root As Control)
        If root.IsDisposed OrElse root.Disposing OrElse Layout(root).PendingDpi Then Return
        ApplyTree(root, Layout(root).Dpi, False)
    End Sub

    Private Sub Collect(c As Control, result As List(Of LogicalLayout))
        If c.IsDisposed OrElse c.Disposing Then Return
        result.Add(Layout(c))
        If c.HasChildren Then
            For Each child As Control In c.Controls
                Collect(child, result)
            Next
        End If
    End Sub

    ' 在 WinForms 调整 Font 和 Bounds 前保存基准。顶级窗口保留 WM_DPICHANGED 建议的屏幕位置和尺寸。
    Private Sub BeforeDpiChange(sender As Object, e As EventArgs)
        Dim root = RootOf(DirectCast(sender, Control))
        If updating OrElse Not root.IsHandleCreated OrElse Layout(root).PendingDpi Then Return
        Dim nodes As New List(Of LogicalLayout)()
        Collect(root, nodes)
        For Each item In nodes
            item.PrepareDpiChange()
            item.PreviousFont = item.Owner.Font
            item.PendingDpi = True
        Next
        root.BeginInvoke(Sub()
                             If Not root.IsDisposed AndAlso Layout(root).PendingDpi Then ApplyTree(root, D3D_D2DInterop.GetCurrentDpi(root), True)
                         End Sub)
    End Sub

    Private Sub WindowDpiChanged(sender As Object, e As DpiChangedEventArgs)
        Dim root = DirectCast(sender, Form)
        If Not root.TopLevel Then Return
        BeforeDpiChange(root, e)
        Layout(root).WindowDpi = e.DeviceDpiNew
    End Sub

    Friend Sub ApplyTree(root As Control, dpi As Integer, monitorChanged As Boolean)
        If updating OrElse root.IsDisposed Then Return
        Dim items As New List(Of LogicalLayout)()
        Collect(root, items)
        Dim zoom = GlobalOptions.UIScale
        Dim rootLayout = Layout(root)
        Dim dialogLayout = rootLayout.DialogLayout
        If items.All(Function(n) n.Zoom = zoom AndAlso n.Dpi = dpi AndAlso Not n.PendingDpi) Then Return
        updating = True
        Dim suspended As Integer = 0
        Dim resumed As Integer = 0
        Try
            Using batch = If(root.IsHandleCreated, D3D_RenderUpdate.Begin(root), Nothing)
                Try
                    For Each item In items
                        If Not monitorChanged AndAlso dialogLayout Is Nothing Then item.Capture()
                        item.Owner.SuspendLayout()
                        suspended += 1
                        TryCast(item.Owner, ModernPanel)?.BeginScaleLayout()
                    Next
                    D3D_RenderCore.InvalidateExistingTextResources(root)
                    For Each item In items
                        If item.Owner.IsDisposed Then
                            resumed += 1
                            Continue For
                        End If
                        If item.PendingDpi Then
                            D3D_D2DInterop.TrackScaledFont(item.PreviousFont, item.Owner.Font, item.Dpi, dpi)
                            item.PreviousFont = Nothing
                        End If
                        If RenderBackendStartup.Requested = RenderBackend.Direct3D12 Then
                            D3D12StartupDispatch.FindPresenter(item.Owner)?.InvalidateScaleResources()
                        End If
                        If dialogLayout IsNot Nothing Then
                            ' 对话框统一重测文本、按钮和命中区域，仍复用常规字体和渲染缓存失效流程。
                            item.Dpi = dpi
                            item.Zoom = zoom
                        ElseIf monitorChanged Then
                            item.CompleteDpiChange(dpi)
                        Else
                            item.Apply(zoom, dpi)
                        End If
                        item.PendingDpi = False
                        ' 外层先完成停靠布局，子控件的锚点以最终客户区计算。
                        resumed += 1
                        item.Owner.ResumeLayout(True)
                    Next
                    If Not root.IsDisposed Then dialogLayout?.Invoke(rootLayout.Scale)
                    For Each item In items
                        If Not item.Owner.IsDisposed Then TryCast(item.Owner, IUIScaleAware)?.OnUIScaleChanged()
                    Next
                Finally
                    For index = suspended - 1 To resumed Step -1
                        Dim c = items(index).Owner
                        If Not c.IsDisposed Then c.ResumeLayout(True)
                    Next
                End Try
            End Using
        Finally
            updating = False
        End Try
        If monitorChanged AndAlso rootLayout.Zoom <> GlobalOptions.UIScale Then RefreshWindow(root)
    End Sub
End Module
