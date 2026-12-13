Imports System.Threading

''' <summary>
''' GPU 动画核心：线程级统一调度器 + 控件级脏区失效。
'''
''' === GPU 路线契约 ===
''' 1. 所有控件的新动画必须接入 <see cref="D3D_AnimationHelper"/>，不再为每个控件单独创建
'''    <see cref="PrecisionTimer"/> 或直接订阅应用级空闲消息。同一 UI 线程内的所有
'''    GPU helper 共享一个高精度调度器，由调度器统一驱动、统一批量失效。
''' 2. <see cref="FPS"/> 语义：大于 0 表示控件自身帧率上限；等于 0 表示不做帧率上限，
'''    但仍由共享 <see cref="PrecisionTimer"/> 驱动，不退回应用级空闲消息。
''' 3. 所有有滚动行为的控件必须提供 <c>AllowSmoothScroll</c> 属性，默认 False。滚动默认走普通
'''    即时模式；当 AllowSmoothScroll=True 时才启用平滑滚动。平滑滚动帧率与控件自身
'''    <c>AnimationFPS</c> 属性同步；没有该属性的滚动控件迁移 GPU 时需要新增。
''' 4. 控件必须通过 <see cref="DirtyRegionProvider"/> 或 <see cref="SetDirtyRectProvider"/> 声明
'''    动画帧需要刷新的区域。Provider 可以请求整控件、一个或多个矩形、或跳过本帧失效。
'''    调度器会按控件聚合这些请求，避免同一 tick 内重复 Invalidate。
''' 5. GPU 不以降低 SSAA 作为默认动画优化手段。SSAA 是高配置用户主动开启的质量选项，动画帧
'''    应尊重控件和全局 SSAA 设置。后续 SSAA 性能优化应优先放在 D2D/SSAA 离屏缓存层，例如
'''    更长生命周期的 per-control/per-size render target、脏区回采、或可复用中间纹理，而不是
'''    在动画核心里静默降级画质。
''' 6. 调度器暴露 <see cref="GetThreadSchedulerSnapshot"/> 供性能分析：可观察当前 driver、活跃
'''    helper 数、tick 数、请求失效次数与实际 flush 次数。
''' </summary>
Friend Class D3D_AnimationHelper
    Implements IDisposable

    Public Enum EasingModeEnum
        ''' <summary>缓出（默认）：从快到慢。</summary>
        EaseOut
        ''' <summary>缓入缓出：从慢到快再到慢。</summary>
        EaseInOut
    End Enum

    Public Delegate Sub DirtyRegionProvider(helper As D3D_AnimationHelper, owner As Control, sink As InvalidateRegionSink)

    Public NotInheritable Class InvalidateRegionSink
        Private ReadOnly _rectangles As New List(Of Rectangle)()
        Private _full As Boolean
        Private _suppressed As Boolean

        Friend ReadOnly Property Rectangles As IReadOnlyList(Of Rectangle)
            Get
                Return _rectangles
            End Get
        End Property

        Friend ReadOnly Property IsFullInvalidation As Boolean
            Get
                Return _full
            End Get
        End Property

        Friend ReadOnly Property IsSuppressed As Boolean
            Get
                Return _suppressed
            End Get
        End Property

        ''' <summary>请求失效整个控件。</summary>
        Public Sub InvalidateAll()
            _full = True
            _suppressed = False
            _rectangles.Clear()
        End Sub

        ''' <summary>添加一个控件客户区坐标中的脏矩形。</summary>
        Public Sub Add(rect As Rectangle)
            If _full OrElse rect.Width <= 0 OrElse rect.Height <= 0 Then Return
            _suppressed = False
            _rectangles.Add(rect)
        End Sub

        ''' <summary>本 tick 不触发 Invalidate，用于平滑滚动小位移聚合等场景。</summary>
        Public Sub SuppressInvalidate()
            _suppressed = True
            _full = False
            _rectangles.Clear()
        End Sub
    End Class

    Public NotInheritable Class SchedulerSnapshot
        Friend Sub New(driverMode As String, activeHelpers As Integer, animationCount As Integer,
                       frameLoopCount As Integer, tickCount As Long, requestedInvalidates As Long,
                       flushedInvalidates As Long, droppedInvalidates As Long)
            Me.DriverMode = driverMode
            Me.ActiveHelpers = activeHelpers
            Me.ActiveAnimations = animationCount
            Me.ActiveFrameLoops = frameLoopCount
            Me.TickCount = tickCount
            Me.RequestedInvalidates = requestedInvalidates
            Me.FlushedInvalidates = flushedInvalidates
            Me.DroppedInvalidates = droppedInvalidates
        End Sub

        Public ReadOnly Property DriverMode As String
        Public ReadOnly Property ActiveHelpers As Integer
        Public ReadOnly Property ActiveAnimations As Integer
        Public ReadOnly Property ActiveFrameLoops As Integer
        Public ReadOnly Property TickCount As Long
        Public ReadOnly Property RequestedInvalidates As Long
        Public ReadOnly Property FlushedInvalidates As Long
        Public ReadOnly Property DroppedInvalidates As Long
    End Class

    Private Shared ReadOnly UncappedIntervalTicks As Long = FrameIntervalTicks(1000)
    Private Const ProgressEpsilon As Single = 0.0001F

    Private Shared Function FrameIntervalTicks(fps As Integer) As Long
        fps = Math.Max(1, fps)
        Return Math.Max(1, CLng(Math.Ceiling(Stopwatch.Frequency / CDbl(fps))))
    End Function

    Private ReadOnly _owner As Control
    Private _progress As Single = 0.0F
    Private _lastRequestedProgress As Single
    Private _startProgress As Single = 0.0F
    Private _target As Single = 0.0F
    Private _animationRunning As Boolean = False
    Private _frameLoopRunning As Boolean = False
    Private _frameLoopHandler As EventHandler
    Private _animationStartTicks As Long = 0
    Private _nextAnimationDispatchTicks As Long = 0
    Private _nextFrameLoopDispatchTicks As Long = 0
    Private _frameLoopNotBefore As Long
    Private _currentSegmentDurationMs As Double = 0
    Private _disposed As Boolean = False
    Private _easingMode As EasingModeEnum = EasingModeEnum.EaseOut
    Private _duration As Integer = 300
    Private _fps As Integer = 60

    Public Sub New(owner As Control)
        ArgumentNullException.ThrowIfNull(owner)
        _owner = owner
    End Sub

    ''' <summary>动画时长（毫秒），0 = 无动画。</summary>
    Public Property Duration As Integer
        Get
            Return _duration
        End Get
        Set(value As Integer)
            _duration = Math.Max(0, value)
        End Set
    End Property

    ''' <summary>动画帧率上限；0 = 不做上限，仍由共享 PrecisionTimer 驱动。</summary>
    Public Property FPS As Integer
        Get
            Return _fps
        End Get
        Set(value As Integer)
            value = Math.Max(0, value)
            If _fps = value Then Return
            _fps = value
            _nextAnimationDispatchTicks = 0
            _nextFrameLoopDispatchTicks = 0
            If IsActive Then CurrentScheduler().Reconfigure()
        End Set
    End Property

    Public Property EasingMode As EasingModeEnum
        Get
            Return _easingMode
        End Get
        Set(value As EasingModeEnum)
            _easingMode = value
        End Set
    End Property

    ''' <summary>
    ''' 动画帧脏区提供器。未设置时默认整控件失效；设置后由 provider 自行决定整控件、
    ''' 局部矩形、多矩形或跳过本帧。
    ''' </summary>
    Public Property DirtyProvider As DirtyRegionProvider

    ''' <summary>失效时是否同时失效子控件。默认 False。</summary>
    Public Property InvalidateChildren As Boolean = False

    ''' <summary>帧回调后是否自动失效控件。回调只更新窗口属性等外部状态时可关闭。</summary>
    Public Property FrameLoopRequestsInvalidate As Boolean = True

    ' When the caller owns the frame deadlines, its cadence already incorporates the requested FPS cap.
    Friend Property FrameLoopUsesExternalDeadline As Boolean

    Public ReadOnly Property Progress As Single
        Get
            Return _progress
        End Get
    End Property

    Friend ReadOnly Property Owner As Control
        Get
            Return _owner
        End Get
    End Property

    Friend ReadOnly Property IsAnimationRunning As Boolean
        Get
            Return _animationRunning
        End Get
    End Property

    Friend ReadOnly Property IsFrameLoopRunning As Boolean
        Get
            Return _frameLoopRunning
        End Get
    End Property

    Friend ReadOnly Property IsActive As Boolean
        Get
            Return _animationRunning OrElse _frameLoopRunning
        End Get
    End Property

    Public Sub SetDirtyRectProvider(provider As Func(Of Rectangle))
        If provider Is Nothing Then
            DirtyProvider = Nothing
        Else
            DirtyProvider =
                Sub(helper, owner, sink)
                    Dim rect = provider()
                    If rect.Width > 0 AndAlso rect.Height > 0 Then
                        sink.Add(rect)
                    Else
                        sink.SuppressInvalidate()
                    End If
                End Sub
        End If
    End Sub

    Public Sub SetImmediate(value As Single)
        StopAnimation()
        _progress = value
        RequestInvalidate()
    End Sub

    Public Sub AnimateTo(target As Single)
        If _disposed Then Return

        ' 高频调用方可能在两帧之间多次修改动画目标；调度器会在下一个到期帧采样最新目标，
        ' 对相同目标重复启动正在运行的片段只会增加调度开销。
        If _animationRunning AndAlso Math.Abs(_target - target) < ProgressEpsilon Then Return

        _target = target
        If Not _owner.IsHandleCreated OrElse _duration <= 0 Then
            StopAnimation()
            _progress = _target
            RequestInvalidate()
            Return
        End If

        _startProgress = _progress
        Dim distance As Single = Math.Abs(_target - _startProgress)
        If distance < 0.001F Then
            StopAnimation()
            _progress = _target
            RequestInvalidate()
            Return
        End If

        _currentSegmentDurationMs = Math.Max(1.0, _duration * CDbl(distance))
        _animationStartTicks = Stopwatch.GetTimestamp()
        _nextAnimationDispatchTicks = 0
        If Not _animationRunning Then
            _animationRunning = True
            CurrentScheduler().Register(Me)
        End If
    End Sub

    Public Sub StopAnimation()
        If Not _animationRunning Then Return
        _animationRunning = False
        _nextAnimationDispatchTicks = 0
        If Not IsActive Then CurrentScheduler().Unregister(Me) Else CurrentScheduler().Reconfigure()
    End Sub

    Public Sub StartFrameLoop(handler As EventHandler)
        ArgumentNullException.ThrowIfNull(handler)
        If _disposed Then Return
        If Not _owner.IsHandleCreated Then Return
        _frameLoopHandler = handler
        _nextFrameLoopDispatchTicks = 0
        If Not _frameLoopRunning Then
            _frameLoopRunning = True
            CurrentScheduler().Register(Me)
        Else
            CurrentScheduler().Reconfigure()
        End If
    End Sub

    ' Animated media can sleep until the encoded frame deadline. The FPS gate still applies.
    Friend ReadOnly Property FrameLoopDeadline As Long
        Get
            Return _frameLoopNotBefore
        End Get
    End Property

    Friend Shared Function GetFrameDispatchTiming() As PrecisionTimer.FrameDispatchTiming
        Return CurrentScheduler().GetFrameDispatchTiming()
    End Function

    Friend Shared Sub QueueAfterFrame(callback As Action(Of Integer))
        CurrentScheduler().QueueAfterFrame(callback)
    End Sub

    Friend Sub SetFrameLoopNotBefore(ticks As Long)
        If _frameLoopNotBefore = ticks Then Return
        _frameLoopNotBefore = ticks
        If _frameLoopRunning Then CurrentScheduler().Reconfigure()
    End Sub

    Public Sub StopFrameLoop()
        If Not _frameLoopRunning Then Return
        _frameLoopRunning = False
        _frameLoopHandler = Nothing
        _nextFrameLoopDispatchTicks = 0
        _frameLoopNotBefore = 0
        If Not IsActive Then CurrentScheduler().Unregister(Me) Else CurrentScheduler().Reconfigure()
    End Sub

    Friend Function Tick(nowTicks As Long, Optional uncappedDue As Boolean = True) As Boolean
        If _disposed OrElse _owner.IsDisposed Then
            Dispose()
            Return False
        End If
        If Not _owner.IsHandleCreated Then
            StopAnimation()
            StopFrameLoop()
            Return False
        End If

        Dim updated As Boolean = False

        If _animationRunning AndAlso ShouldDispatch(nowTicks, _nextAnimationDispatchTicks, uncappedDue) Then
            updated = UpdateAnimation(nowTicks)
            If _animationRunning Then ScheduleNextDispatch(_nextAnimationDispatchTicks, nowTicks)
        End If

        If _frameLoopRunning AndAlso nowTicks >= _frameLoopNotBefore AndAlso
           (FrameLoopUsesExternalDeadline OrElse ShouldDispatch(nowTicks, _nextFrameLoopDispatchTicks, uncappedDue)) Then
            Try
                _frameLoopHandler?.Invoke(Me, EventArgs.Empty)
                updated = updated OrElse FrameLoopRequestsInvalidate
            Catch
                StopFrameLoop()
            End Try
            If _frameLoopRunning AndAlso Not FrameLoopUsesExternalDeadline Then ScheduleNextDispatch(_nextFrameLoopDispatchTicks, nowTicks)
        End If

        If updated Then RequestInvalidate()
        Return updated
    End Function

    Private Function ShouldDispatch(nowTicks As Long, nextTicks As Long, uncappedDue As Boolean) As Boolean
        If _fps <= 0 Then Return uncappedDue
        Return nextTicks <= 0 OrElse nowTicks >= nextTicks
    End Function

    Private Sub ScheduleNextDispatch(ByRef nextTicks As Long, nowTicks As Long)
        If _fps <= 0 Then
            nextTicks = 0
            Return
        End If

        Dim intervalTicks As Long = FrameIntervalTicks(_fps)
        If nextTicks <= 0 Then
            nextTicks = nowTicks + intervalTicks
        Else
            Dim missedIntervals = (nowTicks - nextTicks) \ intervalTicks
            nextTicks += (missedIntervals + 1) * intervalTicks
            If missedIntervals > 0 AndAlso nextTicks - nowTicks < UncappedIntervalTicks Then nextTicks += intervalTicks
        End If
    End Sub

    Friend Function NextDispatchTicks(nowTicks As Long, nextUncappedTick As Long) As Long
        Dim nextTicks As Long = Long.MaxValue
        Dim fallback = If(_fps = 0 AndAlso nextUncappedTick > 0, nextUncappedTick, nowTicks)
        If _animationRunning Then nextTicks = If(_nextAnimationDispatchTicks > 0, _nextAnimationDispatchTicks, fallback)
        If _frameLoopRunning Then
            Dim loopDue = If(FrameLoopUsesExternalDeadline, nowTicks, If(_nextFrameLoopDispatchTicks > 0, _nextFrameLoopDispatchTicks, fallback))
            nextTicks = Math.Min(nextTicks, Math.Max(loopDue, _frameLoopNotBefore))
        End If
        Return nextTicks
    End Function

    Private Function UpdateAnimation(nowTicks As Long) As Boolean
        Dim elapsedMs As Double = (nowTicks - _animationStartTicks) * 1000.0 / Stopwatch.Frequency
        Dim t As Single = CSng(Math.Min(elapsedMs / _currentSegmentDurationMs, 1.0))
        Dim eased As Single
        Select Case _easingMode
            Case EasingModeEnum.EaseInOut
                If t < 0.5F Then
                    eased = 4.0F * t * t * t
                Else
                    eased = 1.0F - CSng(Math.Pow(-2.0 * t + 2.0, 3) / 2.0)
                End If
            Case Else
                eased = 1.0F - CSng(Math.Pow(1.0 - t, 3))
        End Select

        _progress = _startProgress + (_target - _startProgress) * eased
        If t >= 1.0F Then
            _progress = _target
            StopAnimation()
        End If

        If t >= 1.0F Then Return _progress <> _lastRequestedProgress
        Return Math.Abs(_progress - _lastRequestedProgress) >= ProgressEpsilon
    End Function

    Private Sub RequestInvalidate()
        _lastRequestedProgress = _progress
        CurrentScheduler().RequestInvalidate(Me)
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        If _disposed Then Return
        _disposed = True
        _animationRunning = False
        _frameLoopRunning = False
        _frameLoopHandler = Nothing
        _nextAnimationDispatchTicks = 0
        _nextFrameLoopDispatchTicks = 0
        CurrentScheduler().Unregister(Me)
    End Sub

    Public Shared Function GetThreadSchedulerSnapshot() As SchedulerSnapshot
        Return CurrentScheduler().CreateSnapshot()
    End Function

    <ThreadStatic>
    Private Shared _threadScheduler As FrameScheduler

    Friend Shared ReadOnly Property IsSamplingFrame As Boolean
        Get
            Return _threadScheduler IsNot Nothing AndAlso _threadScheduler.IsSamplingFrame
        End Get
    End Property

    Private Shared Function CurrentScheduler() As FrameScheduler
        If _threadScheduler Is Nothing Then _threadScheduler = New FrameScheduler()
        Return _threadScheduler
    End Function

    Private NotInheritable Class FrameScheduler
        Private Enum DriverKind
            None
            Timer
        End Enum

        Private NotInheritable Class InvalidationBucket
            Public Full As Boolean
            Public Children As Boolean
            Public ReadOnly Rectangles As New List(Of Rectangle)()
        End Class

        Private Const MaxDirtyRectsPerControl As Integer = 8
        Private Const FullInvalidateAreaRatio As Double = 0.65
        Private Const MaxPooledInvalidationBuckets As Integer = 64
        Private Const DriverIdleGraceMilliseconds As Integer = 350

        Private ReadOnly _helpers As New List(Of D3D_AnimationHelper)()
        Private ReadOnly _活动快照 As New List(Of D3D_AnimationHelper)()
        Private ReadOnly _afterFrame As New List(Of Action(Of Integer))()
        Private _nextAfterFrameStart As Integer
        Private ReadOnly _timer As New PrecisionTimer()
        Private _idleStop As Global.System.Windows.Forms.Timer
        Private ReadOnly _invalidations As New Dictionary(Of Control, InvalidationBucket)()
        Private ReadOnly _pendingInvalidations As New List(Of KeyValuePair(Of Control, InvalidationBucket))()
        Private ReadOnly _reusableInvalidationBuckets As New Stack(Of InvalidationBucket)()
        Private _nextUncappedTick As Long
        Private _driver As DriverKind = DriverKind.None
        Private _inTick As Boolean
        Private _samplingHelpers As Boolean
        Private _flushingInvalidations As Boolean
        Private _reconfigurePending As Boolean
        Private _tickCount As Long
        Private _requestedInvalidates As Long
        Private _flushedInvalidates As Long
        Private _droppedInvalidates As Long

        Public Sub New()
            AddHandler _timer.Tick, AddressOf TimerTick
        End Sub

        Friend Function GetFrameDispatchTiming() As PrecisionTimer.FrameDispatchTiming
            Return _timer.CurrentFrameDispatch
        End Function

        Friend Sub QueueAfterFrame(callback As Action(Of Integer))
            If _samplingHelpers Then _afterFrame.Add(callback)
        End Sub

        Friend ReadOnly Property IsSamplingFrame As Boolean
            Get
                Return _samplingHelpers
            End Get
        End Property

        Public Sub Register(helper As D3D_AnimationHelper)
            If helper Is Nothing OrElse helper.Owner Is Nothing Then Return
            If Not _helpers.Contains(helper) Then _helpers.Add(helper)
            Reconfigure()
        End Sub

        Public Sub Unregister(helper As D3D_AnimationHelper)
            If helper Is Nothing Then Return
            _helpers.Remove(helper)
            Reconfigure()
        End Sub

        Public Sub Reconfigure()
            If _inTick Then
                _reconfigurePending = True
                Return
            End If

            ApplyConfiguration()
        End Sub

        Private Sub ApplyConfiguration(Optional afterTick As Boolean = False)
            _reconfigurePending = False
            CleanupDeadHelpers()
            If _helpers.Count = 0 Then
                If _driver <> DriverKind.None Then
                    _timer.SetFrameDeadline(Long.MaxValue)
                    If _idleStop Is Nothing Then
                        _idleStop = New Global.System.Windows.Forms.Timer With {.Interval = DriverIdleGraceMilliseconds}
                        AddHandler _idleStop.Tick, AddressOf StopIdleDriver
                    End If
                    If Not _idleStop.Enabled Then _idleStop.Start()
                End If
                _nextUncappedTick = 0
                If _helpers.Capacity > 64 Then _helpers.TrimExcess()
                If _活动快照.Capacity > 64 Then _活动快照.TrimExcess()
                If _pendingInvalidations.Capacity > 64 Then _pendingInvalidations.TrimExcess()
                If _invalidations.Count = 0 AndAlso _invalidations.Capacity > 64 Then _invalidations.TrimExcess()
                Return
            End If

            _idleStop?.Stop()
            UpdateDeadline(Stopwatch.GetTimestamp(), afterTick)
            If _driver = DriverKind.None Then
                ' The WinForms marshaling window persists when a popup or a helper owner is destroyed.
                _timer.FrameContext = New WindowsFormsSynchronizationContext()
                _timer.Start()
                _driver = DriverKind.Timer
                AddHandler Application.ThreadExit, AddressOf StopDriverOnThreadExit
            End If
        End Sub

        Private Sub StopIdleDriver(sender As Object, e As EventArgs)
            If _inTick Then Return
            _idleStop.Stop()
            If _helpers.Count = 0 Then StopDriver()
        End Sub

        Private Sub StopDriverOnThreadExit(sender As Object, e As EventArgs)
            If _threadScheduler IsNot Me Then Return
            StopDriver()
        End Sub

        Private Sub StopDriver()
            If _driver = DriverKind.None Then Return
            RemoveHandler Application.ThreadExit, AddressOf StopDriverOnThreadExit
            _driver = DriverKind.None
            _idleStop?.Dispose()
            _idleStop = Nothing
            _timer.Stop()
            _timer.FrameContext = Nothing
        End Sub

        Private Sub TimerTick(sender As Object, e As EventArgs)
            RunTick()
        End Sub

        Private Sub RunTick()
            If _inTick Then Return
            _inTick = True
            Try
                _tickCount += 1
                Dim nowTicks As Long = Stopwatch.GetTimestamp()
                ' Keep the 1 ms clock on phase so ordinary timer jitter does not accumulate.
                ' Overloaded ticks still yield to the native message queue below.
                Dim uncappedDue = nowTicks >= _nextUncappedTick
                If _nextUncappedTick <= 0 Then
                    _nextUncappedTick = nowTicks + UncappedIntervalTicks
                ElseIf nowTicks >= _nextUncappedTick Then
                    Dim missed = (nowTicks - _nextUncappedTick) \ UncappedIntervalTicks
                    _nextUncappedTick += (missed + 1) * UncappedIntervalTicks
                End If
                _活动快照.AddRange(_helpers)
                _samplingHelpers = True
                For Each helper In _活动快照
                    If helper IsNot Nothing AndAlso helper.IsActive Then helper.Tick(nowTicks, uncappedDue)
                Next
                _samplingHelpers = False
                FlushInvalidations(queueForAnimationFrame:=RenderBackendStartup.Requested = RenderBackend.Direct3D12)
                ' 所有 helper 已采样同一时刻，再统一按外到内派发和提交。
                ' 不跨第二个 WM_TIMER 等待，下一次 Tick 仍由高精度时钟唤醒。
                If Not D3D_RenderUpdate.IsActive AndAlso Not D3D_V5Presentation.IsRendering Then
                    OuterToInnerRefreshScheduler.FlushPendingRequests(stageDx12AnimationFrame:=True)
                    D3D_V5Presentation.FlushPendingFrame(retryDx12Atlas:=RenderBackendStartup.Requested = RenderBackend.Direct3D12)
                    RunAfterFrame()
                End If
            Finally
                _samplingHelpers = False
                OuterToInnerRefreshScheduler.SchedulePendingRequests()
                _afterFrame.Clear()
                _活动快照.Clear()
                _inTick = False
                If _invalidations.Count > 0 Then FlushInvalidations()
                If _reconfigurePending Then
                    ApplyConfiguration(afterTick:=True)
                Else
                    UpdateDeadline(Stopwatch.GetTimestamp(), afterTick:=True)
                End If
            End Try
        End Sub

        Private Sub RunAfterFrame()
            Dim count = _afterFrame.Count
            If count = 0 Then Return
            ' Rotate first access to speculative worker slots without changing render order.
            Dim start = _nextAfterFrameStart Mod count
            If count > 1 Then _nextAfterFrameStart = (start + 1) Mod count
            For i As Integer = 0 To count - 1
                Try
                    _afterFrame((start + i) Mod count).Invoke(count)
                Catch ex As Exception
                    Trace.TraceWarning("Animation post-frame work skipped: {0}", ex.Message)
                End Try
            Next
        End Sub

        Private Sub UpdateDeadline(nowTicks As Long, afterTick As Boolean)
            Dim earliest As Long = Long.MaxValue
            For Each helper In _helpers
                If Not helper.IsActive Then Continue For
                earliest = Math.Min(earliest, helper.NextDispatchTicks(nowTicks, _nextUncappedTick))
            Next
            ' A tick that consumed its budget must yield to the native message pump before another Send.
            If afterTick AndAlso earliest <= nowTicks Then earliest = nowTicks + UncappedIntervalTicks
            _timer.SetFrameDeadline(earliest)
        End Sub

        Public Sub RequestInvalidate(helper As D3D_AnimationHelper)
            If helper Is Nothing Then Return
            Dim owner = helper.Owner
            If owner Is Nothing OrElse owner.IsDisposed OrElse Not owner.IsHandleCreated Then
                _droppedInvalidates += 1
                Return
            End If

            Dim dirtyProvider = helper.DirtyProvider
            Dim fullInvalidation As Boolean = dirtyProvider Is Nothing
            Dim dirtyRectangles As IReadOnlyList(Of Rectangle) = Nothing
            If Not fullInvalidation Then
                Dim sink As New InvalidateRegionSink()
                Try
                    dirtyProvider.Invoke(helper, owner, sink)
                Catch
                    sink.InvalidateAll()
                End Try
                If sink.IsSuppressed Then Return
                fullInvalidation = sink.IsFullInvalidation
                dirtyRectangles = sink.Rectangles
            End If

            Dim hasRects As Boolean = dirtyRectangles IsNot Nothing AndAlso dirtyRectangles.Count > 0
            If Not fullInvalidation AndAlso Not hasRects Then Return

            _requestedInvalidates += 1

            Dim bucket As InvalidationBucket = Nothing
            If Not _invalidations.TryGetValue(owner, bucket) Then
                If _reusableInvalidationBuckets.Count > 0 Then
                    bucket = _reusableInvalidationBuckets.Pop()
                Else
                    bucket = New InvalidationBucket()
                End If
                _invalidations(owner) = bucket
            End If

            bucket.Children = bucket.Children OrElse helper.InvalidateChildren
            If fullInvalidation Then
                bucket.Full = True
                bucket.Rectangles.Clear()
            ElseIf Not bucket.Full Then
                For Each rect In dirtyRectangles
                    AddInvalidationRect(owner, bucket, rect)
                Next
            End If

            If Not _inTick AndAlso Not _flushingInvalidations Then FlushInvalidations()
        End Sub

        Private Sub AddInvalidationRect(owner As Control, bucket As InvalidationBucket, rect As Rectangle)
            If owner Is Nothing OrElse bucket Is Nothing OrElse bucket.Full Then Return
            rect = Rectangle.Intersect(owner.ClientRectangle, rect)
            If rect.Width <= 0 OrElse rect.Height <= 0 Then Return

            Dim mergedRect As Rectangle = rect
            Dim mergedAny As Boolean
            Do
                mergedAny = False
                For i As Integer = bucket.Rectangles.Count - 1 To 0 Step -1
                    Dim existing = bucket.Rectangles(i)
                    If existing.IntersectsWith(mergedRect) OrElse existing.Contains(mergedRect) OrElse mergedRect.Contains(existing) Then
                        mergedRect = Rectangle.Union(existing, mergedRect)
                        bucket.Rectangles.RemoveAt(i)
                        mergedAny = True
                    End If
                Next
            Loop While mergedAny

            bucket.Rectangles.Add(mergedRect)
            If ShouldPromoteToFullInvalidation(owner, bucket) Then
                bucket.Full = True
                bucket.Rectangles.Clear()
            End If
        End Sub

        Private Function ShouldPromoteToFullInvalidation(owner As Control, bucket As InvalidationBucket) As Boolean
            If bucket.Rectangles.Count <= 0 Then Return False
            If bucket.Rectangles.Count > MaxDirtyRectsPerControl Then Return True

            Dim clientArea As Long = CLng(Math.Max(1, owner.ClientSize.Width)) * CLng(Math.Max(1, owner.ClientSize.Height))
            Dim unionRect As Rectangle = Rectangle.Empty
            Dim totalArea As Long = 0
            For Each rect In bucket.Rectangles
                unionRect = If(unionRect.IsEmpty, rect, Rectangle.Union(unionRect, rect))
                totalArea += CLng(rect.Width) * CLng(rect.Height)
            Next
            Dim unionArea As Long = CLng(Math.Max(0, unionRect.Width)) * CLng(Math.Max(0, unionRect.Height))
            Dim threshold As Long = CLng(clientArea * FullInvalidateAreaRatio)
            Return unionArea >= threshold OrElse totalArea >= threshold
        End Function

        Private Sub FlushInvalidations(Optional queueForAnimationFrame As Boolean = False)
            If _invalidations.Count = 0 OrElse _flushingInvalidations Then Return
            _flushingInvalidations = True
            Try
                Do
                    _pendingInvalidations.Clear()
                    For Each item In _invalidations
                        _pendingInvalidations.Add(item)
                    Next
                    _invalidations.Clear()

                    For Each kv In _pendingInvalidations
                        Dim bucket = kv.Value
                        Try
                            Dim owner = kv.Key
                            If owner Is Nothing OrElse owner.IsDisposed OrElse Not owner.IsHandleCreated Then
                                _droppedInvalidates += 1
                                Continue For
                            End If
                            If bucket.Full Then
                                D3D_InvalidationRouter.RequestRender(owner, New Rectangle(Point.Empty, owner.ClientSize), queueForAnimationFrame)
                                _flushedInvalidates += 1
                            Else
                                For Each rect In bucket.Rectangles
                                    If rect.Width <= 0 OrElse rect.Height <= 0 Then Continue For
                                    D3D_InvalidationRouter.RequestRender(owner, rect, queueForAnimationFrame)
                                    _flushedInvalidates += 1
                                Next
                            End If
                        Catch
                            _droppedInvalidates += 1
                        Finally
                            bucket.Full = False
                            bucket.Children = False
                            bucket.Rectangles.Clear()
                            If _reusableInvalidationBuckets.Count < MaxPooledInvalidationBuckets Then
                                _reusableInvalidationBuckets.Push(bucket)
                            End If
                        End Try
                    Next
                    _pendingInvalidations.Clear()
                    If _inTick Then Exit Do
                Loop While _invalidations.Count > 0
            Finally
                _pendingInvalidations.Clear()
                _flushingInvalidations = False
            End Try
        End Sub

        Private Sub CleanupDeadHelpers()
            For i As Integer = _helpers.Count - 1 To 0 Step -1
                Dim h = _helpers(i)
                If h Is Nothing OrElse h._disposed OrElse h.Owner Is Nothing OrElse h.Owner.IsDisposed OrElse Not h.IsActive Then
                    _helpers.RemoveAt(i)
                End If
            Next
        End Sub

        Public Function CreateSnapshot() As SchedulerSnapshot
            CleanupDeadHelpers()
            Dim activeAnimations As Integer = 0
            Dim activeLoops As Integer = 0
            For Each h In _helpers
                If h.IsAnimationRunning Then activeAnimations += 1
                If h.IsFrameLoopRunning Then activeLoops += 1
            Next
            Return New SchedulerSnapshot(
                _driver.ToString(),
                _helpers.Count,
                activeAnimations,
                activeLoops,
                Interlocked.Read(_tickCount),
                Interlocked.Read(_requestedInvalidates),
                Interlocked.Read(_flushedInvalidates),
                Interlocked.Read(_droppedInvalidates))
        End Function
    End Class
End Class

Friend NotInheritable Class D3D_SmoothScrollAnimator
    Implements IDisposable

    Private ReadOnly _owner As Control
    Private ReadOnly _frames As D3D_AnimationHelper
    Private ReadOnly _clock As New D3D_CompositionFrameClock()
    Private _startedAt As Long
    Private _lastTick As Long
    Private _position As Double
    Private _velocity As Double
    Private _to As Double
    Private _durationMs As Integer = 260
    Private _apply As Action(Of Integer)
    Private _disposed As Boolean

    Public Sub New(owner As Control)
        _owner = owner
        _frames = New D3D_AnimationHelper(owner) With {
            .FrameLoopRequestsInvalidate = False, .FrameLoopUsesExternalDeadline = True, .FPS = 0
        }
    End Sub

    Public Property Duration As Integer
        Get
            Return _durationMs
        End Get
        Set(value As Integer)
            _durationMs = Math.Max(0, value)
        End Set
    End Property

    Public Property FPS As Integer
        Get
            Return _frames.FPS
        End Get
        Set(value As Integer)
            _frames.FPS = Math.Max(0, value)
        End Set
    End Property

    Public ReadOnly Property IsRunning As Boolean
        Get
            Return _startedAt <> 0
        End Get
    End Property

    Public ReadOnly Property TargetValue As Integer
        Get
            Return CInt(Math.Round(_to))
        End Get
    End Property

    Friend Shared Sub SetInitialVelocity(ByRef velocity As Double, currentPosition As Double, targetPosition As Double, durationMs As Integer)
        velocity = (targetPosition - currentPosition) * 3000.0 / Math.Max(1, durationMs)
    End Sub

    Friend Shared Function IntegrateSpringPosition(ByRef position As Double, ByRef velocity As Double,
                                                   target As Double, elapsedSeconds As Double,
                                                   durationMs As Integer,
                                                   Optional speedMultiplier As Double = 1.0,
                                                   Optional positionThreshold As Double = 0.5) As Boolean
        If elapsedSeconds <= 0 Then Return Math.Abs(target - position) <= positionThreshold AndAlso Math.Abs(velocity) <= 8.0

        ' Exact critically damped integration preserves velocity when input retargets the scroll.
        Dim omega = 4.2 / Math.Max(0.001, durationMs / 1000.0) * Math.Max(0.1, speedMultiplier)
        Dim errorPosition = position - target
        Dim c = velocity + omega * errorPosition
        Dim decay = Math.Exp(-omega * elapsedSeconds)
        position = target + (errorPosition + c * elapsedSeconds) * decay
        velocity = (velocity - omega * c * elapsedSeconds) * decay
        Return Math.Abs(target - position) <= positionThreshold AndAlso Math.Abs(velocity) <= 8.0
    End Function

    Public Sub Start(currentValue As Integer, targetValue As Integer, applyValue As Action(Of Integer))
        If _disposed Then Return
        If _durationMs <= 0 Then
            StopAnimation()
            applyValue(targetValue)
            Return
        End If

        Dim now = Stopwatch.GetTimestamp()
        Dim wasRunning = IsRunning
        If wasRunning Then
            AdvancePosition(now)
        Else
            If currentValue = targetValue Then
                applyValue(targetValue)
                Return
            End If
            _position = currentValue
            ' Match the existing ease-out's initial speed while retaining it across retargets.
            SetInitialVelocity(_velocity, currentValue, targetValue, _durationMs)
            _startedAt = now
            _lastTick = now
        End If

        _to = targetValue
        _apply = applyValue
        If Not wasRunning Then
            _frames.SetFrameLoopNotBefore(_clock.NextDeadline(_owner, now, FPS))
            _frames.StartFrameLoop(AddressOf Tick)
        End If
    End Sub

    Public Sub StopAnimation()
        _startedAt = 0
        _lastTick = 0
        _velocity = 0
        _apply = Nothing
        _frames.StopFrameLoop()
        _clock.Reset()
    End Sub

    Private Sub AdvancePosition(now As Long)
        If _lastTick = 0 Then
            _lastTick = now
            Return
        End If
        Dim elapsedSeconds = Math.Max(0.0, (now - _lastTick) / CDbl(Stopwatch.Frequency))
        _lastTick = now
        If elapsedSeconds <= 0 Then Return

        ' Exact critically damped spring integration for a stationary target.
        ' Re-targeting therefore changes the goal without resetting position or velocity.
        IntegrateSpringPosition(_position, _velocity, _to, elapsedSeconds, _durationMs)
    End Sub

    Private Sub Tick(sender As Object, e As EventArgs)
        If _startedAt = 0 OrElse _apply Is Nothing Then
            StopAnimation()
            Return
        End If

        Dim now = Stopwatch.GetTimestamp()
        AdvancePosition(now)
        Dim value = CInt(Math.Round(_position))
        Dim callback = _apply
        If Math.Abs(_to - _position) <= 0.5 AndAlso Math.Abs(_velocity) <= 8.0 Then
            Dim finalValue = TargetValue
            StopAnimation()
            callback(finalValue)
            Return
        End If

        _frames.SetFrameLoopNotBefore(_clock.NextDeadline(_owner, now, FPS))
        callback(value)
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        If _disposed Then Return
        _disposed = True
        StopAnimation()
        _frames.Dispose()
    End Sub
End Class
