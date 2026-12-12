Imports System.Diagnostics
Imports System.Reflection
Imports System.Runtime.CompilerServices

''' <summary>
''' V5 纯 GPU 呈现总入口。显式请求在 UI 线程直接渲染提交，内部失效通过批次协调器
''' 合并后按外到内顺序提交；WM_PAINT 只是生命周期桥接，批次合并不依赖其合帧行为。
''' 设备丢失时释放全部 HWND 独占资源，随后由下一次渲染按新设备代次重建。
''' </summary>
Partial Friend NotInheritable Class D3D_V5Presentation
    Private NotInheritable Class RenderBatchState
        Implements IDisposable

        Public ReadOnly Pending As New Dictionary(Of Control, BatchedRenderEntry)()
        Public ReadOnly Batch As New List(Of KeyValuePair(Of Control, BatchedRenderEntry))()
        Public ReadOnly ContinuationTimer As New Timer With {.Interval = 1}
        Public Posted As Boolean
        Public Flushing As Boolean
        Public Disposed As Boolean
        Public Sequence As Long

        Public Sub New()
            AddHandler ContinuationTimer.Tick,
                Sub()
                    ContinuationTimer.Stop()
                    FlushBatchedRenders(Me)
                End Sub
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            If Disposed Then Return
            Disposed = True
            ContinuationTimer.Dispose()
            Pending.Clear()
            If Not Flushing Then Batch.Clear()
            Posted = False
        End Sub
    End Class

    Private Structure BatchedRenderEntry
        Public Rect As Rectangle
        Public Sequence As Long
        Public TreeDepth As Integer
    End Structure

    Private Shared ReadOnly _batchComparer As Comparison(Of KeyValuePair(Of Control, BatchedRenderEntry)) = AddressOf CompareBatchedRenderEntries

    Private Shared Function CompareBatchedRenderEntries(a As KeyValuePair(Of Control, BatchedRenderEntry),
                                                        b As KeyValuePair(Of Control, BatchedRenderEntry)) As Integer
        Dim depthOrder = a.Value.TreeDepth.CompareTo(b.Value.TreeDepth)
        If depthOrder <> 0 Then Return depthOrder
        Return a.Value.Sequence.CompareTo(b.Value.Sequence)
    End Function

    Private Shared ReadOnly _bufferingDisabled As New ConditionalWeakTable(Of Control, Object)()
    <ThreadStatic>
    Private Shared _renderBatch As RenderBatchState
    <ThreadStatic>
    Private Shared _renderDepth As Integer

    Friend Shared ReadOnly Property IsRendering As Boolean
        Get
            Return _renderDepth > 0 OrElse D3D_HwndCompositionPresenter.IsBatchActive OrElse
                (RenderBackendStartup.Requested = RenderBackend.Direct3D12 AndAlso D3D12StartupDispatch.IsBatchActive)
        End Get
    End Property

    Friend Shared Function HasPublishedFrame(control As Control, backend As RenderBackend) As Boolean
        If backend = RenderBackend.Direct3D12 Then
            Return If(D3D12StartupDispatch.FindPresenter(control)?.HasPublishedFrame, False)
        End If
        Dim presenter As D3D_HwndCompositionPresenter = Nothing
        Return _presenters.TryGetValue(control, presenter) AndAlso presenter.HasPublishedFrame
    End Function

    Shared Sub New()
        AddHandler Application.ThreadExit, AddressOf UI线程退出时
        AddHandler D3D_RenderCore.DeviceManager.DeviceLost, AddressOf 设备丢失时
        AddHandler Microsoft.Win32.SystemEvents.DisplaySettingsChanged, AddressOf 显示设置变化时
    End Sub

    Private Sub New()
    End Sub

    Friend Shared Function IsV5Control(control As Control) As Boolean
        If control Is Nothing OrElse Not TypeOf control Is V5_IGpuPresentationSource Then Return False
        Dim transparent = TryCast(control, D3D_INativeTransparentPresentationSource)
        If transparent IsNot Nothing AndAlso transparent.UseNativeTransparentPresentation Then
            Return False
        End If
        Return True
    End Function

    ''' <summary>只释放当前控件的呈现资源，不影响其子树或逻辑事件订阅。</summary>
    Friend Shared Sub SuspendPresentation(control As Control)
        Dim 呈现器 As D3D_HwndCompositionPresenter = Nothing
        If _presenters.TryGetValue(control, 呈现器) Then
            _presenters.Remove(control)
            呈现器.Dispose()
        End If
        移除批次请求(control)
        取消重试(control)
        D3D12StartupDispatch.SuspendPresentation(control)
        D3D_ControlSurfaceRegistry.ReleaseSurfaceResources(control)
    End Sub

    <ThreadStatic>
    Private Shared _boundPageVisibility As List(Of Control)

    Private NotInheritable Class BoundPageVisibilityScope
        Implements IDisposable

        Public Sub New(root As Control)
            If _boundPageVisibility Is Nothing Then _boundPageVisibility = New List(Of Control)()
            _boundPageVisibility.Add(root)
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            _boundPageVisibility.RemoveAt(_boundPageVisibility.Count - 1)
        End Sub
    End Class

    Friend Shared Function BeginBoundPageVisibilityChange(root As Control, keepPage As Boolean) As IDisposable
        Return If(keepPage, New BoundPageVisibilityScope(root), Nothing)
    End Function

    Friend Shared Function IsChangingBoundPageVisibility(control As Control) As Boolean
        If _boundPageVisibility Is Nothing OrElse _boundPageVisibility.Count = 0 Then Return False
        While control IsNot Nothing
            If _boundPageVisibility.Contains(control) Then Return True
            control = control.Parent
        End While
        Return False
    End Function

    Private Shared Function CanRenderOwner(control As Control) As Boolean
        Return control.IsHandleCreated AndAlso (D3D_ControlTreeWalker.IsEffectivelyVisible(control) OrElse
            (RenderBackendStartup.Requested = RenderBackend.Direct3D12 AndAlso D3D12_BackgroundDependencies.HasVisibleConsumers(control)))
    End Function

    Friend Shared Sub RequestPresentationTree(root As Control)
        If root Is Nothing OrElse root.IsDisposed OrElse Not root.Visible Then Return
        If IsV5Control(root) Then
            If RenderBackendStartup.Requested = RenderBackend.Direct3D12 Then
                D3D12StartupDispatch.RequestPresentation(root)
            ElseIf Not HasPublishedFrame(root, RenderBackend.Direct3D11) OrElse Not D3D_ControlSurfaceRegistry.HasCurrentSurface(root) Then
                RequestRenderBatched(root, markSurfaceDirty:=False)
            End If
        End If
        For Each child As Control In root.Controls
            RequestPresentationTree(child)
        Next
    End Sub

    Friend Shared Function Paint(control As Control, renderable As D3D_IGpuRenderable,
                                 Optional dirtyRect As Rectangle = Nothing) As Boolean
        If Not IsV5Control(control) Then Return False
        禁用WinForms双缓冲(control)
        Dim route = RenderBackendStartup.Requested
        Dim dx12 = route = RenderBackend.Direct3D12
        ' Exposure alone does not damage a retained GPU surface. Invalidated and explicit
        ' render requests track content damage even while a page has no visible HWND.
        If dx12 AndAlso Not D3D12StartupDispatch.NeedsPresentation(control) Then Return True
        If route = RenderBackend.Direct3D11 AndAlso
           control.IsHandleCreated AndAlso HasCommittedCurrentDx11Surface(control) Then Return True
        If D3D_RenderUpdate.IsActive OrElse D3D_RenderUpdate.IsCommitting OrElse
           (dx12 AndAlso If(D3D12StartupDispatch.FindPresenter(control)?.Atlas?.Count, 0) > 1) Then
            RequestRenderBatched(control, dirtyRect, markSurfaceDirty:=Not dx12 AndAlso Not IsChangingBoundPageVisibility(control))
            Return True
        End If
        移除批次请求(control)
        立即渲染(control, renderable, dirtyRect)
        ' V5 明确禁止失败后回落到 HDC；即使设备正在重建，也由下一帧 GPU 重试。
        Return True
    End Function

    Friend Shared Sub RequestRender(control As Control, Optional dirtyRect As Rectangle = Nothing)
        If Not IsV5Control(control) OrElse control Is Nothing OrElse control.IsDisposed Then Return
        If D3D_RenderUpdate.IsActive OrElse D3D_RenderUpdate.IsCommitting Then
            RequestRenderBatched(control, dirtyRect)
            Return
        End If
        ' 强制约束：容器层级必须严格按“外到内”提交。父容器表面未完成前，
        ' 不得先提交子控件；重入请求只能失效并排队到当前外层帧结束后处理。
        Dim 有效区域 = dirtyRect
        If 有效区域.Width <= 0 OrElse 有效区域.Height <= 0 Then 有效区域 = New Rectangle(Point.Empty, control.Size)
        有效区域 = Rectangle.Intersect(New Rectangle(Point.Empty, control.Size), 有效区域)
        If 有效区域.Width <= 0 OrElse 有效区域.Height <= 0 Then Return
        If control.InvokeRequired Then
            Try : control.BeginInvoke(Sub() RequestRender(control, 有效区域)) : Catch : End Try
            Return
        End If
        MarkSurfaceDirty(control, 有效区域)
        If Not CanRenderOwner(control) Then
            D3D_RenderDiagnostics.V5InvisibleSkip()
            Return
        End If
        D3D_RenderDiagnostics.V5DirtyRequested(CLng(有效区域.Width) * CLng(有效区域.Height),
                                               CLng(Math.Max(0, control.Width)) * CLng(Math.Max(0, control.Height)))
        ' 内部传播请求统一走 RequestRenderBatched；显式 RequestRender 保持同步。
        移除批次请求(control)
        立即渲染(control, TryCast(control, D3D_IGpuRenderable), requestedDirty:=有效区域, immediatePresentation:=True)
    End Sub

    ''' <summary>
    ''' 将由失效事件、背景依赖或动画 tick 产生的请求合并到当前 UI 线程的下一次提交批次。
    ''' 显式 RequestRender 仍保留同步语义；只有内部传播路径使用此入口。
    ''' </summary>
    Friend Shared Sub RequestRenderBatched(control As Control, Optional dirtyRect As Rectangle = Nothing,
                                          Optional markSurfaceDirty As Boolean = True)
        If Not IsV5Control(control) OrElse control Is Nothing OrElse control.IsDisposed Then Return

        Dim 有效区域 = dirtyRect
        If 有效区域.Width <= 0 OrElse 有效区域.Height <= 0 Then 有效区域 = New Rectangle(Point.Empty, control.Size)
        有效区域 = Rectangle.Intersect(New Rectangle(Point.Empty, control.Size), 有效区域)
        If 有效区域.Width <= 0 OrElse 有效区域.Height <= 0 Then Return

        If control.InvokeRequired Then
            Try
                control.BeginInvoke(CType(
                    Sub() RequestRenderBatched(control, 有效区域, markSurfaceDirty), Action))
            Catch
            End Try
            Return
        End If

        If markSurfaceDirty Then
            D3D_V5Presentation.MarkSurfaceDirty(control, 有效区域)
            D3D_RenderDiagnostics.V5DirtyRequested(CLng(有效区域.Width) * CLng(有效区域.Height),
                                                   CLng(Math.Max(0, control.Width)) * CLng(Math.Max(0, control.Height)))
        End If
        If Not CanRenderOwner(control) Then
            D3D_RenderDiagnostics.V5InvisibleSkip()
            Return
        End If

        Dim state = _renderBatch
        If state Is Nothing Then
            state = New RenderBatchState()
            _renderBatch = state
        End If

        Dim entry As BatchedRenderEntry = Nothing
        If state.Pending.TryGetValue(control, entry) Then
            entry.Rect = Rectangle.Union(entry.Rect, 有效区域)
            state.Pending(control) = entry
        Else
            state.Sequence += 1
            state.Pending(control) = New BatchedRenderEntry With {
                .Rect = 有效区域,
                .Sequence = state.Sequence
            }
        End If
        D3D_RenderDiagnostics.V5BatchRequested()

        If state.Posted OrElse D3D_RenderUpdate.IsActive Then Return
        state.Posted = True
        Try
            ' 普通批次同样必须让出输入优先级。Post/BeginInvoke 会优先于真实
            ' 鼠标输入派发；动画持续失效时，即使没有 Flush 内重入，也会
            ' 连续提交批次，直到一段动画结束才处理已积压的滚轮消息。
            ' WM_TIMER 在输入和 WM_PAINT 之后派发；Paint 仍可提前消费脏区。
            state.ContinuationTimer.Start()
        Catch
            state.Posted = False
        End Try
    End Sub

    Private Shared Sub FlushBatchedRenders(state As RenderBatchState, Optional prepareSurfaces As Boolean = False)
        If state Is Nothing OrElse state.Disposed Then Return
        If state.Flushing Then Return

        state.Posted = False
        If D3D_RenderUpdate.IsActive Then Return
        If state.Pending.Count = 0 Then Return

        Dim batch = state.Batch
        state.Flushing = True
        Try
            batch.Clear()
            For Each item In state.Pending
                batch.Add(item)
            Next
            state.Pending.Clear()
            Dim 批次开始时间 = D3D_RefreshDiagnostics.Start()
            D3D_RenderDiagnostics.V5BatchFlushed(batch.Count)
            For i = 0 To batch.Count - 1
                Dim item = batch(i)
                Dim entry = item.Value
                entry.TreeDepth = 获取控件树深度(item.Key)
                batch(i) = New KeyValuePair(Of Control, BatchedRenderEntry)(item.Key, entry)
            Next
            batch.Sort(_batchComparer)

            ' 初始化事务先完成首次资源准备；持续动画单遍按外到内提交，避免重复遍历。
            Dim 准备耗时 As Dictionary(Of Control, Double) = Nothing
            Dim atlasBatch = RenderBackendStartup.Requested = RenderBackend.Direct3D12
            If prepareSurfaces AndAlso Not atlasBatch AndAlso batch.Count > 1 Then
                If D3D_RenderDiagnostics.Enabled Then 准备耗时 = New Dictionary(Of Control, Double)(batch.Count)
                For Each item In batch
                    If state.Disposed Then Exit For
                    Dim control = item.Key
                    If control Is Nothing OrElse control.IsDisposed OrElse
                       Not control.IsHandleCreated OrElse Not D3D_ControlTreeWalker.IsEffectivelyVisible(control) Then Continue For
                    立即渲染(control, TryCast(control, D3D_IGpuRenderable),
                             requestedDirty:=item.Value.Rect, prepareOnly:=True, 准备耗时:=准备耗时)
                Next
            End If
            If state.Disposed Then Return
            If atlasBatch Then
                D3D12StartupDispatch.BeginBatch()
            Else
                D3D_HwndCompositionPresenter.BeginBatch()
            End If
            Try
                For Each item In batch
                    If state.Disposed Then Exit For
                    Dim 控件 = item.Key
                    If 控件 Is Nothing OrElse 控件.IsDisposed OrElse
                       Not CanRenderOwner(控件) Then Continue For
                    ' An earlier DX12 producer may have dirtied a consumer already in this batch.
                    ' Its pending damage includes that request, so consume the redundant queue entry now.
                    If atlasBatch Then state.Pending.Remove(控件)
                    立即渲染(控件,
                            TryCast(控件, D3D_IGpuRenderable),
                            requestedDirty:=item.Value.Rect, 准备耗时:=准备耗时, allowScrollDeferral:=Not prepareSurfaces)
                Next
            Finally
                If atlasBatch Then
                    D3D12StartupDispatch.EndBatch()
                Else
                    D3D_HwndCompositionPresenter.EndBatch()
                End If
            End Try
            D3D_RefreshDiagnostics.Record(批次开始时间, "RenderBatch")
        Finally
            batch.Clear()
            state.Flushing = False
            If Not state.Disposed Then
                If state.Pending.Count > 0 Then
                    state.Posted = True
                    Try : state.ContinuationTimer.Start() : Catch : state.Posted = False : End Try
                Else
                    state.Posted = False
                End If
            End If
        End Try
    End Sub

    Friend Shared Sub ResumeAfterRenderUpdate()
        FlushPendingFrame(prepareSurfaces:=True)
        If RenderBackendStartup.Requested <> RenderBackend.Direct3D12 Then Return
        ' Explicit sources can publish after their consumers when they live on a
        ' different branch. Settle the resulting damage before uncovering the page.
        ' Bound the synchronous work in case a custom renderer keeps invalidating.
        For pass = 1 To 3
            If _renderBatch Is Nothing OrElse _renderBatch.Pending.Count = 0 Then Exit For
            FlushPendingFrame()
        Next
    End Sub

    ''' <summary>在共享动画 Tick 完成后消费已排序批次，不再等待第二个计时器。</summary>
    Friend Shared Sub FlushPendingFrame(Optional prepareSurfaces As Boolean = False, Optional retryDx12Atlas As Boolean = False)
        If retryDx12Atlas Then D3D12StartupDispatch.QueueDueOwnerRetries()
        Dim state = _renderBatch
        If state Is Nothing OrElse state.Disposed OrElse state.Pending.Count = 0 Then
            If retryDx12Atlas Then D3D12StartupDispatch.FlushDuePublications()
            Return
        End If
        If D3D_RenderUpdate.IsActive Then Return
        If IsRendering Then
            state.Posted = True
            state.ContinuationTimer.Start()
            Return
        End If
        state.ContinuationTimer.Stop()
        FlushBatchedRenders(state, prepareSurfaces)
    End Sub

    Private Shared Sub MarkSurfaceDirty(control As Control, dirty As Rectangle)
        If RenderBackendStartup.Requested = RenderBackend.Direct3D12 Then
            D3D12StartupDispatch.MarkDirty(control, dirty)
        Else
            D3D_ControlSurfaceRegistry.MarkDirty(control, dirty, requestConsumers:=False)
        End If
    End Sub

    Private Shared Sub 移除批次请求(control As Control)
        If control Is Nothing OrElse _renderBatch Is Nothing Then Return
        _renderBatch.Pending.Remove(control)
    End Sub

    Private Shared Sub UI线程退出时(发送者 As Object, 事件参数 As EventArgs)
        _renderBatch?.Dispose()
        _renderBatch = Nothing
    End Sub

    Private Shared Sub 立即渲染(控件 As Control, 可渲染对象 As D3D_IGpuRenderable,
        Optional requestedDirty As Rectangle = Nothing,
        Optional prepareOnly As Boolean = False,
        Optional 准备耗时 As Dictionary(Of Control, Double) = Nothing,
        Optional immediatePresentation As Boolean = False,
        Optional allowScrollDeferral As Boolean = True)
        If Not IsV5Control(控件) OrElse 可渲染对象 Is Nothing OrElse 控件.IsDisposed Then Return
        If Not 控件.IsHandleCreated OrElse 控件.ClientSize.Width <= 0 OrElse 控件.ClientSize.Height <= 0 Then Return
        RenderBackendStartup.ObserveHost(控件)
        Dim route = RenderBackendStartup.Requested
        If Not route.HasValue Then Return
        If Not CanRenderOwner(控件) Then
            D3D_RenderDiagnostics.V5InvisibleSkip()
            Return
        End If
        ' 设计时可见控件只能由 OnPaint 呈现。批次、动画和设备恢复也不能再绑定 HWND visual。
        ' 隐藏的 DX12 背景来源仍需离屏录制，供可见控件采样。
        If RenderBackendStartup.IsDesignerPreview AndAlso 控件.Visible Then
            If Not prepareOnly Then 控件.Invalidate()
            Return
        End If
        RenderBackendStartup.TrackThread()
        If _renderDepth > 0 OrElse (route.Value = RenderBackend.Direct3D12 AndAlso D3D12StartupDispatch.IsPublishing) Then
            If route.Value = RenderBackend.Direct3D12 Then
                RequestRenderBatched(控件, requestedDirty, markSurfaceDirty:=False)
            Else
                控件.Invalidate()
            End If
            Return
        End If

        If route.Value = RenderBackend.Direct3D12 Then
            If prepareOnly Then Return
            ' WinForms 的透明背景可能回调父控件 OnPaint，重入请求必须等本帧结束。
            _renderDepth += 1
            Try
                D3D12StartupDispatch.Render(控件, immediatePresentation, allowScrollDeferral)
            Finally
                _renderDepth -= 1
            End Try
            Return
        End If
        RenderDx11(控件, 可渲染对象, requestedDirty, prepareOnly, 准备耗时)
    End Sub

    Private Shared Sub 禁用WinForms双缓冲(控件 As Control)
        If 控件 Is Nothing OrElse 控件.IsDisposed Then Return
        Dim disabled As Object = Nothing
        If _bufferingDisabled.TryGetValue(控件, disabled) Then Return

        Try
            ' V5 表面直接呈现到当前 HWND。WinForms 自带的双缓冲复制相当于第二套合成器，
            ' 它可能把空白 GDI 缓冲覆盖到刚提交的 GPU 帧上，透明原生子控件触发父级
            ' WM_PAINT 时尤其明显。
            Dim 属性信息 = 控件.GetType().GetProperty(
                "DoubleBuffered",
                BindingFlags.Instance Or BindingFlags.Public Or BindingFlags.NonPublic)
            If 属性信息 IsNot Nothing AndAlso 属性信息.CanWrite Then
                属性信息.SetValue(控件, False, Nothing)
            End If
        Catch
            ' 某些框架控件公开了该属性但没有可写设置器；V5 路径仍然有效，
            ' 这里仅作为避免重复合成的优化。
        End Try

        _bufferingDisabled.GetValue(控件, Function(control) New Object())
    End Sub

    ''' <summary>释放隐藏 HWND 的呈现资源；已访问的绑定页只保留预算内的最终表面。</summary>
    Friend Shared Sub ReleaseHiddenSubtreeResources(root As Control, Optional keepPage As Boolean = False)
        If root Is Nothing OrElse IsRendering OrElse IsChangingBoundPageVisibility(root) Then Return

        D3D12StartupDispatch.ReleaseHiddenSubtreeResources(root, keepPage)
        ReleaseHiddenDx11Presenters(root)

        If keepPage Then
            If RenderBackendStartup.Requested <> RenderBackend.Direct3D12 Then D3D_GpuCache.TrimToBudget(immediate:=True)
        Else
            D3D_ControlSurfaceRegistry.ReleaseUnreferencedSubtree(root)
        End If
    End Sub

End Class
