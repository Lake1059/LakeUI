''' <summary>
''' 合并同一 UI 拍内的刷新请求，并按控件树深度从外到内派发。
''' </summary>
''' <remarks>
''' 该模块只负责统一 invalidate 的时机和顺序，不同步调用 Paint。
''' 这样 resize / layout / 背景穿透失效可以被合并到下一次消息循环，
''' 避免每个控件在同一轮尺寸变化中各自立即发起大量重复刷新。
'''
''' 调用原则：
''' • 普通控件内部状态变化且只影响自身时，优先调用 <see cref="Request(Control, Rectangle, Boolean, Boolean)"/>
'''   传入精确脏区，避免把兄弟控件和子控件一起唤醒。
''' • 容器尺寸变化、字体变化、主题变化这类确实会影响子树布局/绘制的场景，才使用
'''   <see cref="RequestFull(Control, Boolean, Boolean)"/> 且传 <c>invalidateChildren:=True</c>。
''' • 标题栏按钮 hover、标题文字、光标闪烁等局部 UI 反馈不应通过本调度器扩散到客户区；
'''   这些场景保持控件自己的 <c>Invalidate(rect, False)</c> 更可控。
''' • immediate 标记会在 flush 后调用 <c>Update()</c>，只适合字体切换、同步截图等必须
'''   立刻得到新画面的路径；动画和 resize 热路径不要滥用。
'''
''' 坑点：
''' • 本模块不是布局系统，不会调用 PerformLayout；它只是延迟和排序 Invalidate。
''' • 外层容器先于内层子控件派发是背景穿透、超容器背景映射等连带视觉效果的正确性约束，
'''   不是可调整的性能策略。任何优化都必须保留按控件树深度从外到内的顺序，不能并行、倒序或跳层派发。
''' • WinForms 的 InvalidateChildren 会把刷新扩散到子控件。为了保持外到内顺序，本模块把子树
'''   展开成独立请求并按树深排序，而不是直接把 True 传给父控件 Invalidate。
''' • 如果在 flush 过程中又排入请求，会进入下一轮 flush，避免递归重入 Paint。
''' </remarks>
Public Interface IOuterToInnerRefreshFilter
    Function ShouldSuppressOuterToInnerRefresh(target As Control,
                                               rect As Rectangle,
                                               hasFull As Boolean,
                                               invalidateChildren As Boolean,
                                               fromChildrenExpansion As Boolean) As Boolean
End Interface

Public Module OuterToInnerRefreshScheduler

    Private Structure PendingEntry
        Public HasFull As Boolean
        Public Rect As Rectangle
        Public InvalidateChildren As Boolean
        Public FromChildrenExpansion As Boolean
        Public Immediate As Boolean
        Public Interactive As Boolean
        Public Sequence As Long
    End Structure

    <ThreadStatic>
    Private _pending As Dictionary(Of Control, PendingEntry)
    <ThreadStatic>
    Private _dispatchBatch As Dictionary(Of Control, PendingEntry)
    <ThreadStatic>
    Private _dispatchOrder As List(Of (Target As Control, Entry As PendingEntry, Depth As Integer))
    <ThreadStatic>
    Private _expansionRoots As List(Of KeyValuePair(Of Control, PendingEntry))
    <ThreadStatic>
    Private _flushScheduled As Boolean
    <ThreadStatic>
    Private _isFlushing As Boolean
    <ThreadStatic>
    Private _sequence As Long
    <ThreadStatic>
    Private _ownerContext As WindowsFormsSynchronizationContext
    <ThreadStatic>
    Private _interactivePending As Boolean
    <ThreadStatic>
    Private _inputFlushTimer As Timer
    Private ReadOnly _postedFlush As Threading.SendOrPostCallback = AddressOf RunPostedFlush
    Private ReadOnly _compareDispatch As Comparison(Of (Target As Control, Entry As PendingEntry, Depth As Integer)) =
        Function(a, b)
            Dim byDepth = a.Depth.CompareTo(b.Depth)
            Return If(byDepth <> 0, byDepth, a.Entry.Sequence.CompareTo(b.Entry.Sequence))
        End Function
    Private ReadOnly _compareExpansion As Comparison(Of KeyValuePair(Of Control, PendingEntry)) =
        Function(a, b) a.Value.Sequence.CompareTo(b.Value.Sequence)

    Sub New()
        AddHandler Application.ThreadExit, AddressOf OnThreadExit
    End Sub

    Private Sub OnThreadExit(sender As Object, e As EventArgs)
        ' WinForms owns and disposes the marshaling HWND shared with its other synchronization contexts.
        _ownerContext = Nothing
        _pending?.Clear()
        _dispatchBatch?.Clear()
        _dispatchOrder?.Clear()
        _expansionRoots?.Clear()
        _flushScheduled = False
        _interactivePending = False
        _inputFlushTimer?.Dispose()
        _inputFlushTimer = Nothing
    End Sub

    Public Sub Request(control As Control, Optional invalidateChildren As Boolean = False, Optional immediate As Boolean = False)
        Queue(control, Nothing, invalidateChildren, immediate)
    End Sub

    Public Sub Request(control As Control, rect As Rectangle, Optional invalidateChildren As Boolean = False, Optional immediate As Boolean = False)
        If rect.Width <= 0 OrElse rect.Height <= 0 Then Return
        Queue(control, rect, invalidateChildren, immediate)
    End Sub

    Public Sub RequestFull(control As Control, Optional invalidateChildren As Boolean = False, Optional immediate As Boolean = False)
        Queue(control, Nothing, invalidateChildren, immediate)
    End Sub

    Friend Sub RequestAnimationFrame(control As Control, rect As Rectangle)
        Queue(control, rect, invalidateChildren:=False, immediate:=False, queueForAnimationFrame:=True)
    End Sub

    Friend Sub RequestInteractiveFrame(control As Control, rect As Rectangle)
        Queue(control, rect, invalidateChildren:=False, immediate:=False, queueForAnimationFrame:=True, interactive:=True)
    End Sub

    Private Sub Queue(control As Control, rect As Rectangle?, invalidateChildren As Boolean, immediate As Boolean,
                      Optional queueForAnimationFrame As Boolean = False, Optional interactive As Boolean = False)
        If control Is Nothing OrElse control.IsDisposed Then Return
        ' With no HWND (including ancestors), WinForms cannot infer ownership; pre-handle callers must already be on the UI thread.
        If control.InvokeRequired Then
            MarshalRequest(control, rect, invalidateChildren, immediate, queueForAnimationFrame, interactive)
            Return
        End If
        If ShouldSuppressRefresh(control, If(rect, Rectangle.Empty), Not rect.HasValue, invalidateChildren, False) Then Return
        ' WinForms may discard native paint damage for a hidden window. Preserve the
        ' content change independently so a cached bound page can refresh on reveal.
        If Not control.Visible AndAlso D3D_V5Presentation.IsV5Control(control) Then
            D3D_V5Presentation.RequestRenderBatched(control, If(rect, control.ClientRectangle))
        End If
        If Not GlobalOptions.OuterToInnerRefreshSchedulerEnabled AndAlso Not D3D_RenderUpdate.IsActive AndAlso Not queueForAnimationFrame Then
            DirectInvalidate(control, rect, invalidateChildren, immediate)
            Return
        End If

        If _pending Is Nothing Then _pending = New Dictionary(Of Control, PendingEntry)()
        Dim entry As PendingEntry = Nothing
        If _pending.TryGetValue(control, entry) Then
            If rect.HasValue Then
                If Not entry.HasFull Then
                    entry.Rect = If(entry.Rect.Width <= 0 OrElse entry.Rect.Height <= 0,
                                    rect.Value,
                                    Rectangle.Union(entry.Rect, rect.Value))
                End If
            Else
                entry.HasFull = True
                entry.Rect = Rectangle.Empty
            End If
            entry.InvalidateChildren = entry.InvalidateChildren OrElse invalidateChildren
            entry.FromChildrenExpansion = entry.FromChildrenExpansion AndAlso Not invalidateChildren
            entry.Immediate = entry.Immediate OrElse immediate
            entry.Interactive = entry.Interactive OrElse interactive
        Else
            _sequence += 1
            entry = New PendingEntry With {
                .HasFull = Not rect.HasValue,
                .Rect = If(rect, Rectangle.Empty),
                .InvalidateChildren = invalidateChildren,
                .Immediate = immediate,
                .Interactive = interactive,
                .Sequence = _sequence
            }
        End If
        _pending(control) = entry
        _interactivePending = _interactivePending OrElse interactive

        If immediate AndAlso Not D3D_RenderUpdate.IsActive AndAlso CanFlushImmediately(control) Then
            FlushPending()
        ElseIf Not interactive OrElse Not D3D_AnimationHelper.IsSamplingFrame Then
            SchedulePendingRequests()
        End If
    End Sub

    Friend Sub SchedulePendingRequests()
        If Not _isFlushing AndAlso Not D3D_RenderUpdate.IsActive AndAlso _pending IsNot Nothing AndAlso _pending.Count > 0 Then
            ScheduleFlush()
        End If
    End Sub

    Private Sub MarshalRequest(control As Control, rect As Rectangle?, invalidateChildren As Boolean, immediate As Boolean,
                               queueForAnimationFrame As Boolean, interactive As Boolean)
        ' Keep the captured dispatch delegate out of the owner-thread hot path.
        Try
            Dim enqueue As MethodInvoker = Sub() Queue(control, rect, invalidateChildren, immediate, queueForAnimationFrame, interactive)
            If immediate Then
                control.Invoke(enqueue)
            Else
                control.BeginInvoke(enqueue)
            End If
        Catch ex As InvalidOperationException
            ' The control may have lost its last marshaling HWND during teardown.
        End Try
    End Sub

    Private Sub DirectInvalidate(control As Control, rect As Rectangle?, invalidateChildren As Boolean, immediate As Boolean)
        Try
            If control Is Nothing OrElse control.IsDisposed OrElse Not control.IsHandleCreated Then Return
            If rect.HasValue Then
                Dim clipped = Rectangle.Intersect(control.ClientRectangle, rect.Value)
                If clipped.Width <= 0 OrElse clipped.Height <= 0 Then Return
                control.Invalidate(clipped, invalidateChildren)
            Else
                control.Invalidate(control.ClientRectangle, invalidateChildren)
            End If
            If immediate AndAlso CanUpdateImmediately(control) Then control.Update()
        Catch
        End Try
    End Sub

    Private Sub ScheduleFlush()
        If _interactivePending Then
            ' Posted callbacks can run between wheel/drag messages and submit unrelated pending renders.
            ' Let native input drain before the fallback timer; the animation deadline can still flush first.
            If _inputFlushTimer Is Nothing Then
                _inputFlushTimer = New Timer With {.Interval = 1}
                AddHandler _inputFlushTimer.Tick, AddressOf RunInputFlush
            End If
            If Not _inputFlushTimer.Enabled Then _inputFlushTimer.Start()
            Return
        End If
        If _flushScheduled Then Return
        _flushScheduled = True
        ' Use the owner's WinForms marshaling window, not the ambient context or a control that can lose its handle.
        Try
            If _ownerContext Is Nothing Then _ownerContext = New WindowsFormsSynchronizationContext()
            _ownerContext.Post(_postedFlush, Nothing)
        Catch ex As InvalidOperationException
            _ownerContext = Nothing
            _flushScheduled = False
            FlushPending()
        End Try
    End Sub

    Private Sub RunPostedFlush(state As Object)
        _flushScheduled = False
        ' Ordinary work already posted before this input arrived must not promote an input batch.
        If _interactivePending Then
            ScheduleFlush()
            Return
        End If
        FlushPending()
    End Sub

    Private Sub RunInputFlush(sender As Object, e As EventArgs)
        _inputFlushTimer?.Stop()
        FlushPending()
    End Sub

    Private Sub FlushPending(Optional stageDx12AnimationFrame As Boolean = False)
        If D3D_RenderUpdate.IsActive OrElse _isFlushing OrElse _pending Is Nothing OrElse _pending.Count = 0 Then Return
        _isFlushing = True

        Dim stagedInteractive As Boolean = False
        Try
            If _dispatchBatch Is Nothing Then _dispatchBatch = New Dictionary(Of Control, PendingEntry)()
            If _dispatchOrder Is Nothing Then _dispatchOrder = New List(Of (Control, PendingEntry, Integer))()
            Dim stageDx12 = stageDx12AnimationFrame AndAlso RenderBackendStartup.Requested = RenderBackend.Direct3D12
            Do
                If _pending.Count = 0 Then Exit Do
                ' Reentrant callbacks write into the empty pending buffer, not the batch being dispatched.
                Dim batch = _pending
                _pending = _dispatchBatch
                _dispatchBatch = batch
                _interactivePending = False

                ' 子树必须在排序前展开到当前批次。旧实现把子控件重新写回 _pending，导致父子本来
                ' 已同时待刷新时，子控件在下一轮再次失效；合并到本批既消除重复，又不改变外到内顺序。
                Dim 派发开始时间 = D3D_RefreshDiagnostics.Start()
                ExpandVisibleChildrenIntoBatch(batch)

                Dim order = _dispatchOrder
                Dim needsSort = batch.Count > 1
                For Each item In batch
                    order.Add((item.Key, item.Value, If(needsSort, GetTreeDepth(item.Key), 0)))
                Next

                ' 正确性约束：深度小的容器必须先派发，同层才按请求顺序排列。
                If needsSort Then order.Sort(_compareDispatch)

                For Each item In order
                    Dim ctrl = item.Target
                    If ctrl Is Nothing OrElse ctrl.IsDisposed OrElse Not ctrl.IsHandleCreated Then Continue For

                    Dim entry = item.Entry
                    Dim rect As Rectangle
                    If entry.HasFull Then
                        rect = ctrl.ClientRectangle
                    Else
                        rect = Rectangle.Intersect(ctrl.ClientRectangle, entry.Rect)
                    End If
                    If rect.Width <= 0 OrElse rect.Height <= 0 Then Continue For
                    If ShouldSuppressRefresh(ctrl, rect, entry.HasFull, entry.InvalidateChildren, entry.FromChildrenExpansion) Then Continue For

                    Try
                        ctrl.Invalidate(rect, False)
                        ' Interactive frames share the current batch on both backends. A later WM_PAINT reuses the current surface.
                        Dim interactive = entry.Interactive AndAlso RenderBackendStartup.Requested.HasValue
                        If (stageDx12 OrElse interactive OrElse D3D_RenderUpdate.IsCommitting) AndAlso D3D_V5Presentation.IsV5Control(ctrl) AndAlso
                           Not D3D_PaintBridge.IsDesignTimeControl(ctrl) Then
                            D3D_V5Presentation.RequestRenderBatched(ctrl, rect)
                            stagedInteractive = stagedInteractive OrElse interactive
                        End If
                        RemovePendingRequestCoveredByCurrentDispatch(ctrl, rect, entry)
                        If entry.Immediate AndAlso Not D3D_RenderUpdate.IsCommitting AndAlso CanUpdateImmediately(ctrl) Then ctrl.Update()
                    Catch
                    End Try
                Next
                order.Clear()
                batch.Clear()
                D3D_RefreshDiagnostics.Record(派发开始时间, "InvalidationBatch")
            Loop
        Finally
            _dispatchBatch?.Clear()
            _dispatchOrder?.Clear()
            _expansionRoots?.Clear()
            _isFlushing = False
            If _pending.Count > 0 Then
                ScheduleFlush()
            Else
                _interactivePending = False
                If _inputFlushTimer IsNot Nothing AndAlso _inputFlushTimer.Enabled Then _inputFlushTimer.Stop()
            End If
        End Try
        If stagedInteractive AndAlso Not stageDx12AnimationFrame AndAlso Not D3D_RenderUpdate.IsCommitting Then
            D3D_V5Presentation.FlushPendingFrame()
        End If
    End Sub

    Friend Sub ResumeAfterRenderUpdate()
        FlushPendingRequests()
    End Sub

    ''' <summary>UI 线程上的动画采样结束后，仍按原有深度规则派发已合并请求。</summary>
    Friend Sub FlushPendingRequests(Optional stageDx12AnimationFrame As Boolean = False)
        If D3D_RenderUpdate.IsActive Then Return
        If _isFlushing OrElse _pending Is Nothing OrElse _pending.Count = 0 Then Return
        FlushPending(stageDx12AnimationFrame)
    End Sub

    Private Sub RemovePendingRequestCoveredByCurrentDispatch(control As Control,
                                                             dispatchedRect As Rectangle,
                                                             dispatchedEntry As PendingEntry)
        ' 父容器 Invalidate 会同步触发背景穿透消费者再次 Request。若目标稍后已在本批完整派发，
        ' 保留该请求只会在下一轮重复一次表面合成；覆盖范围不足时则绝不能合并。
        Dim queued As PendingEntry = Nothing
        If Not _pending.TryGetValue(control, queued) Then Return
        If queued.Immediate AndAlso Not dispatchedEntry.Immediate Then Return
        If queued.Interactive AndAlso Not dispatchedEntry.Interactive Then Return

        Dim subtreeCovered = dispatchedEntry.InvalidateChildren OrElse dispatchedEntry.FromChildrenExpansion
        If queued.InvalidateChildren AndAlso Not subtreeCovered Then Return

        Dim regionCovered As Boolean
        If dispatchedEntry.HasFull Then
            regionCovered = True
        ElseIf queued.HasFull Then
            regionCovered = False
        Else
            regionCovered = dispatchedRect.Contains(queued.Rect)
        End If
        If regionCovered Then _pending.Remove(control)
    End Sub

    Private Sub ExpandVisibleChildrenIntoBatch(batch As Dictionary(Of Control, PendingEntry))
        If batch Is Nothing OrElse batch.Count = 0 Then Return

        Dim nextSequence As Long = 0
        For Each item In batch
            If item.Value.Sequence > nextSequence Then nextSequence = item.Value.Sequence
            If item.Value.InvalidateChildren AndAlso Not item.Value.FromChildrenExpansion Then
                If _expansionRoots Is Nothing Then _expansionRoots = New List(Of KeyValuePair(Of Control, PendingEntry))()
                _expansionRoots.Add(item)
            End If
        Next
        If _expansionRoots Is Nothing OrElse _expansionRoots.Count = 0 Then Return
        Dim expansionRoots = _expansionRoots
        If expansionRoots.Count > 1 Then expansionRoots.Sort(_compareExpansion)

        For Each item In expansionRoots
            Dim parent = item.Key
            If parent Is Nothing OrElse parent.IsDisposed OrElse Not parent.IsHandleCreated Then Continue For
            Dim parentRect = If(item.Value.HasFull,
                                parent.ClientRectangle,
                                Rectangle.Intersect(parent.ClientRectangle, item.Value.Rect))
            If parentRect.Width <= 0 OrElse parentRect.Height <= 0 Then Continue For
            If ShouldSuppressRefresh(parent,
                                     parentRect,
                                     item.Value.HasFull,
                                     item.Value.InvalidateChildren,
                                     item.Value.FromChildrenExpansion) Then Continue For
            Try
                For Each child As Control In parent.Controls
                    AddVisibleSubtreeToBatch(child, item.Value.Immediate, batch, nextSequence)
                Next
            Catch
            End Try
        Next
        expansionRoots.Clear()
    End Sub

    Private Sub AddVisibleSubtreeToBatch(child As Control,
                                         immediate As Boolean,
                                         batch As Dictionary(Of Control, PendingEntry),
                                         ByRef nextSequence As Long)
        If child Is Nothing OrElse child.IsDisposed OrElse
           Not D3D_ControlTreeWalker.IsEffectivelyVisible(child) Then Return
        Dim shouldQueue As Boolean = child.Width > 0 AndAlso child.Height > 0
        If shouldQueue Then
            If ShouldSuppressRefresh(child, child.ClientRectangle, True, False, True) Then Return
            Dim entry As PendingEntry = Nothing
            If batch.TryGetValue(child, entry) Then
                entry.HasFull = True
                entry.Rect = Rectangle.Empty
                entry.Immediate = entry.Immediate OrElse immediate
                batch(child) = entry
            Else
                nextSequence += 1
                batch(child) = New PendingEntry With {
                    .HasFull = True,
                    .Rect = Rectangle.Empty,
                    .InvalidateChildren = False,
                    .FromChildrenExpansion = True,
                    .Immediate = immediate,
                    .Sequence = nextSequence
                }
            End If
        End If

        Try
            For Each grandChild As Control In child.Controls
                AddVisibleSubtreeToBatch(grandChild, immediate, batch, nextSequence)
            Next
        Catch
        End Try
    End Sub

    Private Function GetTreeDepth(ctrl As Control) As Integer
        Return D3D_ControlTreeWalker.GetTreeDepth(ctrl)
    End Function

    Private Function ShouldSuppressRefresh(control As Control,
                                           rect As Rectangle,
                                           hasFull As Boolean,
                                           invalidateChildren As Boolean,
                                           fromChildrenExpansion As Boolean) As Boolean
        Dim current As Control = control
        While current IsNot Nothing
            Dim filter = TryCast(current, IOuterToInnerRefreshFilter)
            If filter IsNot Nothing Then
                Try
                    If filter.ShouldSuppressOuterToInnerRefresh(control, rect, hasFull, invalidateChildren, fromChildrenExpansion) Then Return True
                Catch
                End Try
            End If
            current = current.Parent
        End While
        Return False
    End Function

    Private Function CanUpdateImmediately(control As Control) As Boolean
        If control Is Nothing OrElse control.IsDisposed Then Return False
        If D3D_PaintBridge.IsPainting(control) Then Return False
        Return True
    End Function

    Private Function CanFlushImmediately(control As Control) As Boolean
        If _isFlushing Then Return False
        Return CanUpdateImmediately(control)
    End Function

End Module
