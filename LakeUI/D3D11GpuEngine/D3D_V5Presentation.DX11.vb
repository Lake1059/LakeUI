Imports System.Diagnostics

Partial Friend NotInheritable Class D3D_V5Presentation

    Private Shared ReadOnly _presenters As New Dictionary(Of Control, D3D_HwndCompositionPresenter)()
    Private Shared ReadOnly _retryTimers As New Dictionary(Of Control, Timer)()

    Private Shared ReadOnly _已订阅控件 As New HashSet(Of Control)()

    Friend Shared Function GetPresenterForDiagnostics(control As Control) As D3D_HwndCompositionPresenter
        Dim presenter As D3D_HwndCompositionPresenter = Nothing
        _presenters.TryGetValue(control, presenter)
        Return presenter
    End Function

    Friend Shared Function HasCommittedCurrentDx11Surface(control As Control) As Boolean
        Dim presenter As D3D_HwndCompositionPresenter = Nothing
        Return _presenters.TryGetValue(control, presenter) AndAlso
            presenter.HasCommitted(D3D_ControlSurfaceRegistry.GetCurrentSurface(control))
    End Function

    Private Shared Function 获取或创建呈现器(控件 As Control) As D3D_HwndCompositionPresenter
        Dim 呈现器 As D3D_HwndCompositionPresenter = Nothing
        If _presenters.TryGetValue(控件, 呈现器) Then Return 呈现器
        呈现器 = New D3D_HwndCompositionPresenter(控件, D3D_RenderCore.DeviceManager)
        _presenters(控件) = 呈现器
        If Not _已订阅控件.Add(控件) Then Return 呈现器
        AddHandler 控件.HandleDestroyed, AddressOf 句柄销毁时
        AddHandler 控件.HandleCreated, AddressOf 句柄创建时
        AddHandler 控件.SizeChanged, AddressOf 控件几何变化时
        AddHandler 控件.LocationChanged, AddressOf 控件几何变化时
        AddHandler 控件.ParentChanged, AddressOf 控件几何变化时
        AddHandler 控件.VisibleChanged, AddressOf 控件可见性变化时
        AddHandler 控件.Disposed, AddressOf 控件释放时
        Return 呈现器
    End Function

    Friend Shared Sub RetryPresentation(控件 As Control)
        排队重试(控件)
    End Sub

    Private Shared Sub 排队重试(控件 As Control, Optional frameLatencyDeferred As Boolean = False)
        If 控件 Is Nothing OrElse 控件.IsDisposed OrElse Not 控件.IsHandleCreated Then Return
        Dim 重试计时器 As Timer = Nothing
        Dim 重试间隔 = If(frameLatencyDeferred, 16, 250)
        If _retryTimers.TryGetValue(控件, 重试计时器) Then
            重试计时器.Interval = 重试间隔
            Return
        End If
        重试计时器 = New Timer() With {.Interval = 重试间隔}
        AddHandler 重试计时器.Tick,
            Sub()
                If 控件.IsDisposed Then
                    取消重试(控件)
                    Return
                End If
                If 控件.IsHandleCreated AndAlso D3D_ControlTreeWalker.IsEffectivelyVisible(控件) Then
                    ' 重新加入按深度排序的批次，禁止按计时器触发顺序直接提交。
                    取消重试(控件)
                    QueuePresentationRetry(控件)
                Else
                    取消重试(控件)
                End If
            End Sub
        _retryTimers(控件) = 重试计时器
        重试计时器.Start()
    End Sub

    Private Shared Sub QueuePresentationRetry(control As Control)
        ' 帧延迟重试只需提交，保留已完成的表面，不重新标脏。
        RequestRenderBatched(control, markSurfaceDirty:=False)
    End Sub

    Private Shared Sub 取消重试(控件 As Control)
        Dim 重试计时器 As Timer = Nothing
        If 控件 Is Nothing OrElse Not _retryTimers.TryGetValue(控件, 重试计时器) Then Return
        _retryTimers.Remove(控件)
        重试计时器.Stop()
        重试计时器.Dispose()
    End Sub

    Private Shared Sub 设备丢失时(发送者 As Object, 事件参数 As EventArgs)
        释放设备资源()
        For Each 控件 In _presenters.Keys.ToArray()
            排队重试(控件)
        Next
    End Sub

    Friend Shared Sub DetachDx11ForSwitch()
        If _presenters.Count = 0 Then Return
        For Each presenter In _presenters.Values
            presenter.DetachForSwitch()
        Next
        Dim device = D3D_RenderCore.DeviceManager.CompositionDevice
        device.Commit().CheckError()
        device.WaitForCommitCompletion().CheckError()
        For Each control In _retryTimers.Keys.ToArray()
            取消重试(control)
        Next
    End Sub

    Friend Shared Sub PrepareForDeviceReset()
        释放设备资源()
    End Sub

    ''' <summary>
    ''' 在设备级清理完整结束后，按外到内顺序重新提交指定窗体已有的 V5 表面。
    ''' 这里只扫描已经创建过 presenter 的控件，不扩散到普通 WinForms 子控件。
    ''' </summary>
    Friend Shared Sub RequestRenderAfterCleanup(form As Form)
        For Each 控件 In 获取清理恢复目标(form)
            RequestRender(控件)
        Next
    End Sub

    Private Shared Function 获取清理恢复目标(form As Form) As Control()
        If form Is Nothing OrElse form.IsDisposed Then Return Array.Empty(Of Control)()

        Dim targets As New HashSet(Of Control)()
        For Each control In D3D_ControlSurfaceRegistry.GetRecoveryTargets(form)
            targets.Add(control)
        Next
        For Each control In _presenters.Keys.
            Where(Function(控件)
                      If 控件 Is Nothing OrElse 控件.IsDisposed OrElse
                         Not 控件.IsHandleCreated Then Return False
                      Return Object.ReferenceEquals(D3D_RenderCore.ResolveCompositorForm(控件), form)
                  End Function)
            If D3D_ControlTreeWalker.IsEffectivelyVisible(control) AndAlso D3D_V5Presentation.IsV5Control(control) Then targets.Add(control)
        Next
        Return targets.OrderBy(Function(control) 获取控件树深度(control)).ToArray()
    End Function

    Private Shared Function 获取控件树深度(控件 As Control) As Integer
        Return D3D_ControlTreeWalker.GetTreeDepth(控件)
    End Function

    Private Shared Sub 释放设备资源()
        For Each 呈现器 In _presenters.Values
            Try : 呈现器.HandleDeviceLost() : Catch : End Try
        Next
        D3D_ControlSurfaceRegistry.HandleDeviceLost()
    End Sub

    Private Shared Function 是呈现目标临时重建异常(异常 As Exception) As Boolean
        If 异常 Is Nothing Then Return False
        Return CUInt(CLng(异常.HResult) And &HFFFFFFFFL) = &H80070005UI
    End Function

    Private Shared Sub 句柄销毁时(发送者 As Object, 事件参数 As EventArgs)
        Dim 控件 = TryCast(发送者, Control)
        If 控件 Is Nothing Then Return
        ' 句柄可以在控件未释放时重建，呈现器事件订阅保持到控件释放。
        _bufferingDisabled.Remove(控件)
        Dim 呈现器 As D3D_HwndCompositionPresenter = Nothing
        If _presenters.TryGetValue(控件, 呈现器) Then
            呈现器.Dispose()
            _presenters.Remove(控件)
        End If
        取消重试(控件)
        移除批次请求(控件)
        D3D_ControlSurfaceRegistry.ReleaseSurfaceResources(控件)
        If 控件.RecreatingHandle AndAlso Not 控件.IsDisposed Then
            Try : 控件.BeginInvoke(Sub() RequestRender(控件)) : Catch : End Try
        End If
    End Sub

    Private Shared Sub 控件释放时(发送者 As Object, 事件参数 As EventArgs)
        Dim 控件 = TryCast(发送者, Control)
        If 控件 IsNot Nothing Then
            If _已订阅控件.Remove(控件) Then
                RemoveHandler 控件.HandleDestroyed, AddressOf 句柄销毁时
                RemoveHandler 控件.HandleCreated, AddressOf 句柄创建时
                RemoveHandler 控件.SizeChanged, AddressOf 控件几何变化时
                RemoveHandler 控件.LocationChanged, AddressOf 控件几何变化时
                RemoveHandler 控件.ParentChanged, AddressOf 控件几何变化时
                RemoveHandler 控件.VisibleChanged, AddressOf 控件可见性变化时
                RemoveHandler 控件.Disposed, AddressOf 控件释放时
            End If
            _bufferingDisabled.Remove(控件)
        End If
        If 控件 IsNot Nothing Then
            移除批次请求(控件)
        End If
        句柄销毁时(发送者, 事件参数)
    End Sub

    Private Shared Sub 句柄创建时(发送者 As Object, 事件参数 As EventArgs)
        RequestRender(TryCast(发送者, Control))
    End Sub

    Private Shared Sub 控件几何变化时(发送者 As Object, 事件参数 As EventArgs)
        Dim 控件 = TryCast(发送者, Control)
        If 控件 Is Nothing Then Return
        Dim 几何更新来源 = TryCast(控件, V5_IGeometryUpdateSource)
        If 几何更新来源 IsNot Nothing AndAlso 几何更新来源.IsGeometryUpdateInProgress Then Return
        If Not D3D_ControlTreeWalker.IsEffectivelyVisible(控件) Then
            ReleaseHiddenSubtreeResources(控件)
            Return
        End If
        ' 同一轮布局可连续改变尺寸、位置和父级；合并中间状态，仍标记背景坐标失效。
        RequestRenderBatched(控件)
    End Sub

    Private Shared Sub 控件可见性变化时(发送者 As Object, 事件参数 As EventArgs)
        Dim control = DirectCast(发送者, Control)
        If Not IsChangingBoundPageVisibility(control) Then 控件几何变化时(发送者, 事件参数)
    End Sub

    Private Shared Sub 显示设置变化时(发送者 As Object, 事件参数 As EventArgs)
        Dim 所有者 = _presenters.Keys.FirstOrDefault(Function(控件) 控件 IsNot Nothing AndAlso Not 控件.IsDisposed AndAlso 控件.IsHandleCreated)
        If 所有者 Is Nothing Then Return
        Try
            所有者.BeginInvoke(Sub()
                                  If 所有者.IsDisposed Then Return
                                  D3D_RenderCore.ResetRenderCore()
                              End Sub)
        Catch
        End Try
    End Sub

    Private Shared Sub RenderDx11(控件 As Control, 可渲染对象 As D3D_IGpuRenderable, requestedDirty As Rectangle,
                                   prepareOnly As Boolean, 准备耗时 As Dictionary(Of Control, Double))
        Dim designerPreview = RenderBackendStartup.IsDesignerPreview
        Dim retryDirty = True
        _renderDepth += 1
        Try
            Dim 绘制后处理 As Action(Of D3D_PaintContext) = Nothing
            If designerPreview Then
                ' 选择装饰可能在 WM_PAINT 的脏区之外改变，设计时重绘整面。
                requestedDirty = 控件.ClientRectangle
                D3D_ControlSurfaceRegistry.MarkDirty(控件, requestedDirty, requestConsumers:=False)
                绘制后处理 = Sub(context) D3D_PaintBridge.绘制设计时选择装饰(context, 控件)
            End If
            ' 当前调用已经占用一个外层渲染槽。RenderGpu 内部不得同步驱动子控件，
            ' 以免打破外到内顺序或形成父子互相触发的递归。
            Dim 渲染开始时间 = Stopwatch.GetTimestamp()
            Dim traceFrame = D3D_FrameTimeline.Log.IsEnabled()
            Dim traceHandle = If(traceFrame, 控件.Handle.ToInt64(), 0L)
            If traceFrame Then D3D_FrameTimeline.Log.RenderStarted(traceHandle, 0, 渲染开始时间)
            Dim 控件表面 As D3D_ControlSurface
            Try
                控件表面 = D3D_ControlSurfaceRegistry.RenderControl(控件, 可渲染对象,
                                                                     If(requestedDirty.Width > 0 AndAlso requestedDirty.Height > 0,
                                                                        requestedDirty,
                                                                        New Rectangle(Point.Empty, 控件.Size)),
                                                                     绘制后处理)
            Finally
                If traceFrame Then D3D_FrameTimeline.Log.RenderFinished(traceHandle, 0, Stopwatch.GetTimestamp())
            End Try
            If 控件表面 Is Nothing Then Return
            Dim 渲染毫秒数 = Stopwatch.GetElapsedTime(渲染开始时间).TotalMilliseconds
            Dim 呈现器 = 获取或创建呈现器(控件)
            If prepareOnly Then
                呈现器.Prepare()
                If 准备耗时 IsNot Nothing Then 准备耗时(控件) = 渲染毫秒数
                Return
            End If
            Dim 已准备毫秒数 As Double
            If 准备耗时 IsNot Nothing AndAlso 准备耗时.TryGetValue(控件, 已准备毫秒数) Then
                渲染毫秒数 += 已准备毫秒数
                准备耗时.Remove(控件)
            End If
            ' 映射消费者可能在来源控件收到自身渲染请求前，先完成其持久表面渲染。
            ' 因此仅凭表面为最新状态，不能证明 HWND 合成表面已经包含该修订版本。
            If 呈现器.HasPresented(控件表面) Then
                取消重试(控件)
                Return
            End If
            Dim 提交开始时间 = Stopwatch.GetTimestamp()
            If D3D_FrameTimeline.Log.IsEnabled() Then D3D_FrameTimeline.Log.FrameRecorded(控件.Handle.ToInt64(), 控件表面.Revision, 提交开始时间)
            If Not 呈现器.Present(控件表面, 渲染毫秒数) Then
                排队重试(控件)
                Return
            End If
            D3D_RefreshDiagnostics.Record(提交开始时间, "Present", 控件)
            取消重试(控件)
            D3D_RenderCore.NotifyControlInvalidated(控件, 控件表面.LastRenderedDirtyRegion)
        Catch 异常 As Exception
            If D3D_RenderCore.DeviceManager.HandleDeviceLost(异常) Then
                排队重试(控件)
                Return
            End If
            If 是呈现目标临时重建异常(异常) Then
                排队重试(控件)
                Return
            End If
            If designerPreview Then
                retryDirty = False
                Debug.WriteLine(异常)
                Return
            End If
            Throw
        Finally
            _renderDepth -= 1
            ' 保留 RenderGpu 内部产生的失效请求，例如布局或字体重新计算。
            ' 这些请求不能重入提交，因此在当前帧完成后再排队补交一帧。
            If retryDirty AndAlso _renderDepth = 0 AndAlso D3D_ControlSurfaceRegistry.IsDirty(控件) AndAlso Not _retryTimers.ContainsKey(控件) Then
                RequestRenderBatched(控件)
            End If
        End Try
    End Sub

    Private Shared Sub ReleaseHiddenDx11Presenters(root As Control)
        For Each control In _presenters.Keys.ToArray()
            If control Is Nothing OrElse control.IsDisposed OrElse
               Not D3D_ControlTreeWalker.IsDescendantOrSelf(control, root) OrElse
               D3D_ControlTreeWalker.IsEffectivelyVisible(control) Then Continue For

            Dim presenter As D3D_HwndCompositionPresenter = Nothing
            If _presenters.TryGetValue(control, presenter) Then
                presenter.Dispose()
                _presenters.Remove(control)
            End If
            取消重试(control)
            移除批次请求(control)
        Next
    End Sub
End Class
