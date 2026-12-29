Imports System.Runtime.CompilerServices
Imports System.Diagnostics

' The panel shares its tab's surface. Only its child pages start new presentation groups.
Friend Interface ID3D12BoundPageHost
End Interface

Friend Module D3D12StartupDispatch
    Private group As D3D12_DeviceManager
    Private ownerThread As Integer
    Private recovering As Boolean
    Private ReadOnly presenters As New ConditionalWeakTable(Of Control, D3D12_CompositionPresenter)()

    ' Page churn must not repack or replace the caption and border flip buffers.
    Private ReadOnly atlases As New Dictionary(Of (Host As Control, Page As Control, Chrome As Boolean), D3D12_WindowAtlas)()
    Private batchDepth As Integer
    Private ReadOnly startupValidatedHosts As New HashSet(Of Form)()

    Private ReadOnly pendingAtlases As New HashSet(Of D3D12_WindowAtlas)()
    Private ReadOnly atlasRetries As New Dictionary(Of D3D12_WindowAtlas, RetryState)()
    Private ReadOnly ownerRetries As New Dictionary(Of Control, RetryState)()
    Private retryTimer As Timer
    Private retryTimerDue As Long = Long.MaxValue
    Private flushingAtlases As Boolean
    Private renderingOwner As Control
    Private releaseRenderingOwner As Boolean

    Private Structure RetryState
        Public Attempts As Integer
        Public Errors As Integer
        Public Due As Long
        Public Busy As Boolean
        Public Minimized As Boolean
    End Structure

    Friend ReadOnly Property IsBatchActive As Boolean
        Get
            Return batchDepth > 0 OrElse flushingAtlases
        End Get
    End Property

    Friend ReadOnly Property IsRecordingBatch As Boolean
        Get
            Return batchDepth > 0
        End Get
    End Property

    Friend ReadOnly Property IsPublishing As Boolean
        Get
            Return flushingAtlases
        End Get
    End Property

    Friend Sub BeginBatch()
        batchDepth += 1
    End Sub

    Friend Sub EndBatch()
        batchDepth -= 1
        If batchDepth = 0 Then
            startupValidatedHosts.Clear()
            FlushAtlases()
            If recovering OrElse RenderBackendStartup.Failure IsNot Nothing Then Return
            Try
                ' If every atlas was deferred, still execute producers for background consumers.
                group?.FlushSubmissions()
                D3D_GpuCache.TrimToBudget()
            Catch ex As Exception
                If Not ScheduleDeviceRecovery(ex) Then ReportStartupFailure(ex)
            End Try
        End If
    End Sub

    Friend Sub QueueAtlas(atlas As D3D12_WindowAtlas)
        pendingAtlases.Add(atlas)
    End Sub

    Friend Function ResumeMinimizedAtlas(atlas As D3D12_WindowAtlas) As Boolean
        Dim state As RetryState
        Dim resumePublication = atlasRetries.TryGetValue(atlas, state) AndAlso state.Minimized
        If Not (resumePublication OrElse atlas.HasDeferredRecordings) OrElse atlas.IsHostMinimized Then Return False
        ' Restore can be delivered inside layout. Queue recordings before retrying publication.
        Dim owners = atlas.TakeDeferredRecordings()
        For Each owner In owners
            ResumeMinimizedOwner(owner)
            D3D_V5Presentation.RequestRenderBatched(owner, markSurfaceDirty:=False)
        Next
        If resumePublication Then
            state.Minimized = False
            state.Due = Environment.TickCount64
            atlasRetries(atlas) = state
            ArmEarlierRetry(state.Due)
        End If
        Return owners.Length > 0
    End Function

    Private Sub FlushAtlases(Optional immediateAtlas As D3D12_WindowAtlas = Nothing)
        If flushingAtlases OrElse recovering OrElse pendingAtlases.Count = 0 OrElse RenderBackendStartup.Failure IsNot Nothing Then Return
        flushingAtlases = True
        Try
            For Each atlas In pendingAtlases.ToArray()
                If Not RenderBackendSwitching.InTransition Then
                    Dim status As RetryState
                    atlasRetries.TryGetValue(atlas, status)
                    If atlas.IsHostMinimized Then
                        ' Preserve staged damage and any recovery history, but do not poll a minimized HWND.
                        If Not status.Minimized Then
                            status.Minimized = True
                            status.Due = Long.MaxValue
                            atlasRetries(atlas) = status
                        End If
                        Continue For
                    End If
                    ' The restore notification can arrive after this flush. Do not present old pixels ahead of the queued recordings.
                    If (status.Minimized OrElse atlas.HasDeferredRecordings) AndAlso ResumeMinimizedAtlas(atlas) Then Continue For
                End If
                If IsWaiting(atlasRetries, atlas, allowBusy:=atlas Is immediateAtlas) Then
                    D3D_RefreshDiagnostics.Record(D3D_RefreshDiagnostics.Start(), "Dx12AtlasRetryDeferred", atlas.Host)
                    Continue For
                End If
                Try
                    Dim state As RetryState
                    If atlasRetries.TryGetValue(atlas, state) AndAlso state.Errors >= 3 Then
                        If Not atlas.TryRebuildPresentation() Then
                            BackOff(atlasRetries, atlas, Nothing, preserveErrors:=True)
                            Continue For
                        End If
                        state.Errors = 0
                        atlasRetries(atlas) = state
                    End If
                    Dim busy As Boolean
                    If atlas.Flush(busy) Then
                        If Not atlas.HasPendingPublication Then pendingAtlases.Remove(atlas)
                        atlasRetries.Remove(atlas)
                    Else
                        BackOff(atlasRetries, atlas, Nothing, transientBusy:=busy)
                    End If
                Catch ex As Exception
                    If ScheduleDeviceRecovery(ex) Then Exit For
                    If ReportStartupFailure(ex) Then Exit For
                    BackOff(atlasRetries, atlas, ex)
                End Try
            Next
        Finally
            flushingAtlases = False
        End Try
    End Sub

    Friend Sub FlushDuePublications()
        If ownerThread <> Environment.CurrentManagedThreadId OrElse batchDepth <> 0 OrElse
           D3D_V5Presentation.IsRendering OrElse D3D_RenderUpdate.IsActive OrElse RenderBackendSwitching.InTransition Then Return
        If atlasRetries.Count > 0 Then FlushAtlases()
    End Sub

    Friend Sub QueueDueOwnerRetries()
        If ownerThread <> Environment.CurrentManagedThreadId OrElse ownerRetries.Count = 0 OrElse recovering OrElse
           batchDepth <> 0 OrElse flushingAtlases OrElse RenderBackendStartup.Requested <> RenderBackend.Direct3D12 OrElse
           RenderBackendStartup.Failure IsNot Nothing OrElse RenderBackendSwitching.InTransition OrElse
           D3D_RenderUpdate.IsActive OrElse D3D_V5Presentation.IsRendering Then Return
        For Each owner In ownerRetries.Keys.ToArray()
            If owner.IsDisposed OrElse Not owner.IsHandleCreated OrElse owner.ClientSize.Width <= 0 OrElse owner.ClientSize.Height <= 0 OrElse
               Not (D3D_ControlTreeWalker.IsEffectivelyVisible(owner) OrElse D3D12_BackgroundDependencies.HasVisibleConsumers(owner)) Then
                ownerRetries.Remove(owner)
            ElseIf Not IsWaiting(ownerRetries, owner) Then
                D3D_V5Presentation.RequestRenderBatched(owner, markSurfaceDirty:=False)
            End If
        Next
    End Sub

    Private Function IsWaiting(Of T)(retries As Dictionary(Of T, RetryState), item As T, Optional allowBusy As Boolean = False) As Boolean
        Dim state As RetryState
        Return Not RenderBackendSwitching.InTransition AndAlso retries.TryGetValue(item, state) AndAlso
            Not (allowBusy AndAlso state.Busy) AndAlso state.Due > Environment.TickCount64
    End Function

    Private Sub BackOff(Of T)(retries As Dictionary(Of T, RetryState), item As T, failure As Exception,
                             Optional preserveErrors As Boolean = False, Optional transientBusy As Boolean = False)
        Dim state As RetryState
        retries.TryGetValue(item, state)
        state.Busy = transientBusy
        state.Minimized = False
        If failure IsNot Nothing AndAlso Not state.Busy Then
            If state.Errors = 0 Then Trace.TraceWarning("DX12 frame retry: {0}", failure)
            state.Errors = Math.Min(state.Errors + 1, 3)
        ElseIf Not preserveErrors Then
            state.Errors = 0
        End If
        If state.Busy Then
            state.Errors = 0
            state.Attempts = 0
        End If
        state.Due = Environment.TickCount64 + If(state.Busy, 4, 16 << Math.Min(state.Attempts, 6))
        If Not state.Busy Then state.Attempts = Math.Min(state.Attempts + 1, 7)
        retries(item) = state
        ArmEarlierRetry(state.Due)
    End Sub

    Private Sub ArmEarlierRetry(due As Long)
        ' A burst of busy controls must not rescan the retry tables or reset a timer that can wake sooner.
        If due >= retryTimerDue Then Return
        Dim started = D3D_RefreshDiagnostics.Start()
        If retryTimer Is Nothing Then
            retryTimer = New Timer()
            AddHandler retryTimer.Tick, AddressOf RetryTick
            AddHandler Application.ThreadExit, AddressOf RenderingThreadExit
        End If
        retryTimer.Interval = CInt(Math.Clamp(due - Environment.TickCount64, 1L, 1024L))
        retryTimer.Start()
        retryTimerDue = due
        D3D_RefreshDiagnostics.Record(started, "Dx12RetryTimerArmed")
    End Sub

    Private Sub ArmRemainingRetries()
        Dim nextDue = If(recovering, Environment.TickCount64 + 16, Long.MaxValue)
        For Each state In ownerRetries.Values
            nextDue = Math.Min(nextDue, state.Due)
        Next
        For Each state In atlasRetries.Values
            nextDue = Math.Min(nextDue, state.Due)
        Next
        If nextDue = Long.MaxValue Then
            retryTimer.Stop()
            retryTimerDue = Long.MaxValue
        Else
            ArmEarlierRetry(nextDue)
        End If
    End Sub

    Private Sub RetryTick(sender As Object, e As EventArgs)
        retryTimer.Stop()
        retryTimerDue = Long.MaxValue
        If RenderBackendStartup.Requested <> RenderBackend.Direct3D12 OrElse RenderBackendStartup.Failure IsNot Nothing Then Return
        If D3D_V5Presentation.IsRendering OrElse D3D_RenderUpdate.IsActive OrElse RenderBackendSwitching.InTransition Then
            ArmRemainingRetries()
            Return
        End If
        If recovering Then
            RecoverDevice()
            Return
        End If
        D3D_V5Presentation.FlushPendingFrame(retryDx12Atlas:=True)
        If retryTimer IsNot Nothing Then ArmRemainingRetries()
    End Sub

    Private Sub RenderingThreadExit(sender As Object, e As EventArgs)
        If ownerThread = 0 OrElse ownerThread = Environment.CurrentManagedThreadId Then ReleaseBackend()
    End Sub

    Private Function ReportStartupFailure(ex As Exception) As Boolean
        If TypeOf ex Is TimeoutException Then Return False
        If RenderBackendStartup.Active.HasValue AndAlso Not RenderBackendSwitching.InTransition Then Return False
        RenderBackendStartup.Failed(ex)
        If Not RenderBackendSwitching.InTransition AndAlso ownerThread = Environment.CurrentManagedThreadId Then ReleaseBackend()
        Return True
    End Function

    Friend Function NeedsPresentation(owner As Control) As Boolean
        If RenderBackendStartup.IsDesignerPreview Then Return True
        Dim presenter = FindPresenter(owner)
        Return presenter Is Nothing OrElse Not presenter.PendingDamage.IsEmpty OrElse
            Not presenter.HasPublishedFrame OrElse Not presenter.MatchesOwner() OrElse
            (presenter.Atlas IsNot Nothing AndAlso Not presenter.Atlas.MatchesGroup(FindAtlasGroup(owner)))
    End Function

    Friend Sub RequestPresentation(owner As Control)
        If NeedsPresentation(owner) Then D3D_V5Presentation.RequestRenderBatched(owner, markSurfaceDirty:=False)
    End Sub

    Friend Sub MarkDirty(owner As Control, dirty As Rectangle)
        Dim presenter = FindPresenter(owner)
        If presenter Is Nothing Then Return
        If dirty.Width <= 0 OrElse dirty.Height <= 0 Then dirty = owner.ClientRectangle
        dirty = Rectangle.Intersect(dirty, owner.ClientRectangle)
        If dirty.Width <= 0 OrElse dirty.Height <= 0 Then Return
        presenter.PendingDamage = If(presenter.PendingDamage.IsEmpty, dirty, Rectangle.Union(presenter.PendingDamage, dirty))
    End Sub

    Friend Function FindPresenter(owner As Control) As D3D12_CompositionPresenter
        Dim result As D3D12_CompositionPresenter = Nothing
        If owner IsNot Nothing Then presenters.TryGetValue(owner, result)
        Return result
    End Function

    Friend Sub CheckVisibleTree(root As Control)
        If root Is Nothing OrElse root.IsDisposed OrElse Not root.Visible Then Return
        If D3D_V5Presentation.IsV5Control(root) AndAlso Not TypeOf root Is ID3D12Renderable Then
            Throw New NotSupportedException($"Missing native DX12 renderer for {root.GetType().FullName}.")
        End If
        If root.HasChildren Then
            For Each child As Control In root.Controls
                CheckVisibleTree(child)
            Next
        End If
    End Sub

    Friend Sub Render(owner As Control, Optional immediatePresentation As Boolean = False,
                      Optional allowScrollDeferral As Boolean = True)
        Dim current = Environment.CurrentManagedThreadId
        Dim previous = Threading.Volatile.Read(ownerThread)
        If previous <> 0 AndAlso previous <> current Then Return ' DX12 state is owned by one UI thread.
        If RenderBackendStartup.Failure IsNot Nothing OrElse recovering Then Return
        ' Visibility and Atlas deferrals are rechecked below: transactions and new consumers can bypass them.
        Dim retry As RetryState
        If ownerRetries.TryGetValue(owner, retry) AndAlso Not retry.Minimized AndAlso
           IsWaiting(ownerRetries, owner, allowBusy:=immediatePresentation) Then
            D3D_RefreshDiagnostics.Record(D3D_RefreshDiagnostics.Start(), "Dx12OwnerRetryDeferred", owner)
            Return
        End If
        Dim designerPreview = RenderBackendStartup.IsDesignerPreview
        Dim source = TryCast(owner, ID3D12Renderable)
        If source Is Nothing Then
            If designerPreview Then Return
            If RenderBackendStartup.Active = RenderBackend.Direct3D12 Then
                Dim host = D3D_RenderCore.ResolveCompositorForm(owner)
                ' A DX12 frame can publish while a window is still waiting for its first display.
                ' Keep first-display fallback available and isolate failures in the running window.
                If host IsNot Nothing AndAlso WindowFirstFrame.IsPending(host) Then
                    WindowFirstFrame.ReportFailure(host, New NotSupportedException($"Missing native DX12 renderer for {owner.GetType().FullName}."))
                End If
                Return
            End If
        End If
        renderingOwner = owner
        Try
            previous = Threading.Interlocked.CompareExchange(ownerThread, current, 0)
            If previous <> 0 AndAlso previous <> current Then Return
            If Not designerPreview AndAlso RenderBackendStartup.Active Is Nothing Then
                Dim host = D3D_RenderCore.ResolveCompositorForm(owner)
                If host IsNot Nothing AndAlso (batchDepth = 0 OrElse startupValidatedHosts.Add(host)) Then CheckVisibleTree(host)
            End If
            If source Is Nothing Then Throw New NotSupportedException($"Missing native DX12 renderer for {owner.GetType().FullName}.")
            ' A skipped chrome draw would otherwise publish the transparent clear as a frame.
            Dim chrome = TryCast(owner, ThisIsYourWindow.ChromeOverlayControl)
            If chrome IsNot Nothing AndAlso Not chrome.CanRenderChrome12 Then
                ownerRetries.Remove(owner)
                Return
            End If
            If group Is Nothing Then group = New D3D12_DeviceManager()
            Dim presenter = presenters.GetValue(owner, AddressOf Attach)
            Dim canDefer = allowScrollDeferral AndAlso Not immediatePresentation AndAlso Not designerPreview AndAlso
                           Not RenderBackendSwitching.InTransition AndAlso Not D3D_RenderUpdate.IsCommitting
            Dim attachedAtlas = presenter.Atlas
            If canDefer AndAlso presenter.HasPublishedFrame AndAlso presenter.RetainedContent IsNot Nothing AndAlso
               attachedAtlas IsNot Nothing AndAlso attachedAtlas.IsHostMinimized AndAlso attachedAtlas.MatchesGroup(FindAtlasGroup(owner)) AndAlso
               Not D3D12_BackgroundDependencies.HasVisibleConsumers(owner) Then
                attachedAtlas.DeferRecording(owner)
                If ownerRetries.TryGetValue(owner, retry) Then
                    retry.Minimized = True
                    retry.Due = Long.MaxValue
                    ownerRetries(owner) = retry
                End If
                Return
            End If
            attachedAtlas?.ForgetDeferredRecording(owner)
            ResumeMinimizedOwner(owner)
            chrome?.PrepareChrome12()
            If Not presenter.TryResize() Then
                DeferBusyOwner(owner)
                Return
            End If
            Dim visible = D3D_ControlTreeWalker.IsEffectivelyVisible(owner)
            If visible AndAlso Not designerPreview Then
                Dim key = FindAtlasGroup(owner)
                If presenter.Atlas IsNot Nothing AndAlso Not presenter.Atlas.MatchesGroup(key) Then DetachAtlas(presenter)
                If presenter.Atlas Is Nothing Then AttachAtlas(presenter, key)
            End If
            Dim chromeKey = chrome?.ChromeCacheKey()
            Dim damage = presenter.PendingDamage
            presenter.PendingDamage = Rectangle.Empty
            If visible AndAlso Not designerPreview AndAlso TypeOf owner Is ID3D12ParentView AndAlso presenter.TryShareParent(damage) Then
                ' The parent supplies both the retained pixels and the composition visual's bounds.
            ElseIf Not designerPreview AndAlso presenter.ViewParent Is Nothing AndAlso presenter.RetainedContent IsNot Nothing AndAlso
               (damage.IsEmpty OrElse (chromeKey IsNot Nothing AndAlso Equals(chromeKey, presenter.ChromeKey))) Then
                If visible AndAlso Not presenter.HasPublishedFrame AndAlso Not presenter.Atlas.HasPublicationFor(presenter) Then
                    presenter.StageRetainedContent()
                End If
            Else
                Try
                    Dim coverage = TryCast(owner, D3D_IGpuDirtyRegionCoverage)
                    If designerPreview OrElse coverage Is Nothing OrElse Not coverage.CoversDirtyRegion(damage) Then damage = Rectangle.Empty
                    ' WM_PAINT can render a lone Atlas slot outside a batch, but must still yield when the GPU is busy.
                    Dim allowWait = RenderBackendSwitching.InTransition OrElse (immediatePresentation AndAlso batchDepth = 0)
                    If Not presenter.TryRenderFrame(Sub(context)
                        Dim opacity = TryCast(owner, D3D_IBackgroundOpacitySource)
                        Dim provider = TryCast(owner, D3D_IBackgroundSourceProvider)
                        Dim explicitSource As Control = Nothing
                        If Not If(opacity?.IsBackgroundOpaque, False) AndAlso
                           Not (provider IsNot Nothing AndAlso provider.TryGetBackgroundSource(explicitSource) AndAlso explicitSource IsNot Nothing) Then
                            context.DrawInheritedBackdrop()
                        End If
                        source.RenderGpu12(context)
                    End Sub, damage, allowWait) Then
                        MarkDirty(owner, damage)
                        DeferBusyOwner(owner)
                        Return
                    End If
                Catch
                    MarkDirty(owner, Rectangle.Empty)
                    Throw
                End Try
                presenter.ChromeKey = chromeKey
            End If
            If Not D3D_ControlTreeWalker.IsEffectivelyVisible(owner) Then
                Dim retirements As New List(Of Action)()
                ParkPresenter(presenter, retirements)
                RetireFrameResources(retirements)
            End If
            ownerRetries.Remove(owner)
            If batchDepth = 0 Then FlushAtlases(If(immediatePresentation, presenter.Atlas, Nothing))
        Catch ex As Exception
            If ScheduleDeviceRecovery(ex) Then Return
            If releaseRenderingOwner OrElse owner.IsDisposed OrElse Not owner.IsHandleCreated Then Return
            If Not ReportStartupFailure(ex) Then
                BackOff(ownerRetries, owner, ex)
            End If
        Finally
            renderingOwner = Nothing
            If releaseRenderingOwner Then
                releaseRenderingOwner = False
                ReleasePresenter(owner)
                If Not owner.IsDisposed AndAlso owner.IsHandleCreated AndAlso D3D_V5Presentation.IsV5Control(owner) Then RequestPresentation(owner)
            End If
        End Try
    End Sub

    Private Sub ResumeMinimizedOwner(owner As Control)
        Dim state As RetryState
        If Not ownerRetries.TryGetValue(owner, state) OrElse Not state.Minimized Then Return
        state.Minimized = False
        state.Due = Environment.TickCount64
        ownerRetries(owner) = state
    End Sub

    Private Sub DeferBusyOwner(owner As Control)
        If releaseRenderingOwner OrElse owner.IsDisposed OrElse Not owner.IsHandleCreated Then Return
        If D3D_FrameTimeline.Log.IsEnabled() Then D3D_FrameTimeline.Log.GpuBusy(owner.Handle.ToInt64(), 1, Stopwatch.GetTimestamp())
        D3D_RefreshDiagnostics.Record(D3D_RefreshDiagnostics.Start(), "Dx12OwnerFenceBusy", owner)
        BackOff(ownerRetries, owner, Nothing, transientBusy:=True)
    End Sub

    Friend ReadOnly Property CurrentGroup As D3D12_DeviceManager
        Get
            Return group
        End Get
    End Property

    Private Function ScheduleDeviceRecovery(failure As Exception) As Boolean
        If recovering Then Return True
        If RenderBackendSwitching.InTransition OrElse RenderBackendStartup.Active <> RenderBackend.Direct3D12 Then Return False
        If group Is Nothing Then Return False
        If Not group.RequiresRecovery Then
            Select Case failure.HResult
                Case &H887A0005, &H887A0006, &H887A0007, &H887A0020 ' Device removed, hung, reset or driver internal error.
                Case Else
                    Return False
            End Select
        End If
        recovering = True
        Trace.TraceWarning("DX12 device recovery: {0}", failure)
        ArmEarlierRetry(Environment.TickCount64 + 16)
        Return True
    End Function

    Private Sub RecoverDevice()
        ' Keep the published route and replay all live trees on a new generation.
        ' A window without a live HWND will request its frame when shown again.
        Dim hosts = Application.OpenForms.Cast(Of Form)().Cast(Of Control)().Concat(atlases.Keys.Select(Function(key) key.Host)).
            Where(Function(host) Not host.IsDisposed AndAlso Not host.InvokeRequired).Distinct().ToArray()
        ReleaseBackend()
        For Each host In hosts
            D3D_V5Presentation.RequestPresentationTree(host)
        Next
        D3D_V5Presentation.FlushPendingFrame()
    End Sub

    Friend Sub Install(candidate As D3D12_DeviceManager)
        If group IsNot Nothing Then Throw New InvalidOperationException("DX12 device group already installed.")
        group = candidate
    End Sub

    Friend Sub FlushTransitionFrames()
        ' A switch can wait briefly for back-pressure without pumping unrelated UI messages.
        Dim started = Stopwatch.GetTimestamp()
        While (ownerRetries.Count > 0 OrElse atlasRetries.Count > 0) AndAlso
              RenderBackendStartup.Failure Is Nothing AndAlso Stopwatch.GetElapsedTime(started).TotalMilliseconds < 250
            For Each owner In ownerRetries.Keys.ToArray()
                D3D_V5Presentation.RequestRenderBatched(owner, markSurfaceDirty:=False)
            Next
            D3D_V5Presentation.FlushPendingFrame()
            FlushAtlases()
            If ownerRetries.Count > 0 OrElse atlasRetries.Count > 0 Then Threading.Thread.Sleep(1)
        End While
    End Sub

    Friend Sub DrainForSwitch()
        If group IsNot Nothing AndAlso Not group.WaitForIdle(TimeSpan.FromSeconds(2)) Then Throw New TimeoutException("DX12 queue drain timed out.")
    End Sub

    ' Creating a direct queue repeatedly can leave driver handles behind. Only keep a
    ' drained queue for a quick return switch; never park the presenters or textures.
    Private standby As D3D12_DeviceManager

    Friend Sub ReleaseStandby()
        standby?.Dispose()
        standby = Nothing
    End Sub

    Friend Function PrepareCandidate() As D3D12_DeviceManager
        Dim previous = standby
        standby = Nothing
        If previous IsNot Nothing Then
            If previous.CanResume() Then Return previous
            previous.Dispose()
        End If
        Return New D3D12_DeviceManager()
    End Function

    Friend Sub ReleaseBackend(Optional allowStandby As Boolean = False)
        recovering = False
        ownerRetries.Clear()
        atlasRetries.Clear()
        pendingAtlases.Clear()
        retryTimerDue = Long.MaxValue
        If retryTimer IsNot Nothing Then
            RemoveHandler Application.ThreadExit, AddressOf RenderingThreadExit
            retryTimer.Dispose()
            retryTimer = Nothing
        End If
        ReleasePresenters()
        ReleaseStandby()
        If allowStandby AndAlso group IsNot Nothing AndAlso group.SuspendForSwitch() Then
            standby = group
        Else
            group?.Dispose()
        End If
        group = Nothing
        ownerThread = 0
    End Sub

    Private Sub ReleasePresenters()
        For Each pair In presenters.ToArray()
            ReleasePresenter(pair.Key, notifyConsumers:=False)
        Next
        For Each atlas In atlases.Values.ToArray()
            atlas.Dispose()
        Next
        atlases.Clear()
    End Sub

    Private Function Attach(owner As Control) As D3D12_CompositionPresenter
        Dim presenter As New D3D12_CompositionPresenter(owner, group)
        AddHandler owner.Invalidated, AddressOf InvalidatePaint
        AddHandler owner.VisibleChanged, AddressOf VisibilityChanged
        AddHandler owner.HandleDestroyed, AddressOf HandleDestroyed
        AddHandler owner.ParentChanged, AddressOf ParentChanged
        Return presenter
    End Function

    Private Function FindAtlasGroup(owner As Control) As (Host As Control, Page As Control, Chrome As Boolean)
        Dim root = owner
        Dim page As Control = Nothing
        ' Use the nearest bound page, not its panel: the previous page stays visible
        ' as a cover until the incoming page publishes. Keep the real HWND host for
        ' minimize/restore, timing and device recovery even for embedded Forms.
        While root.Parent IsNot Nothing
            If page Is Nothing AndAlso TypeOf root.Parent Is ID3D12BoundPageHost Then page = root
            root = root.Parent
        End While
        Return (root, page, TypeOf owner Is ThisIsYourWindow.ChromeOverlayControl)
    End Function

    Private Sub AttachAtlas(presenter As D3D12_CompositionPresenter, key As (Host As Control, Page As Control, Chrome As Boolean))
        Dim atlas As D3D12_WindowAtlas = Nothing
        If Not atlases.TryGetValue(key, atlas) Then
            atlas = New D3D12_WindowAtlas(group, key)
            atlases.Add(key, atlas)
            ' A top-level Hide need not raise VisibleChanged on its child HWNDs.
            ' The static handler lives on the form, not in a registry that roots it.
            If TypeOf key.Host Is Form Then
                RemoveHandler key.Host.VisibleChanged, AddressOf HostVisibilityChanged
                AddHandler key.Host.VisibleChanged, AddressOf HostVisibilityChanged
            End If
        End If
        atlas.Attach(presenter)
        presenter.Atlas = atlas
    End Sub

    Private Sub DetachAtlas(presenter As D3D12_CompositionPresenter)
        Dim atlas = presenter.Atlas
        If atlas Is Nothing Then Return
        Dim retry As RetryState
        If ownerRetries.TryGetValue(presenter.OwnerControl, retry) AndAlso retry.Minimized Then ownerRetries.Remove(presenter.OwnerControl)
        presenter.Atlas = Nothing
        atlas.Detach(presenter)
        presenter.InvalidatePublication()
        If Not atlas.HasPendingPublication Then
            pendingAtlases.Remove(atlas)
            atlasRetries.Remove(atlas)
        End If
        If atlas.Count = 0 Then
            atlases.Remove(atlas.GroupKey)
            atlas.Dispose()
        End If
    End Sub

    Private Sub InvalidatePaint(sender As Object, e As InvalidateEventArgs)
        Dim owner = DirectCast(sender, Control)
        MarkDirty(owner, e.InvalidRect)
        If Not owner.Visible AndAlso D3D12_BackgroundDependencies.HasVisibleConsumers(owner) Then RequestPresentation(owner)
    End Sub

    Private Sub HostVisibilityChanged(sender As Object, e As EventArgs)
        Dim host = DirectCast(sender, Form)
        If host.IsDisposed OrElse host.Disposing OrElse Not host.IsHandleCreated OrElse Not host.TopLevel OrElse
           group Is Nothing OrElse ownerThread <> Environment.CurrentManagedThreadId OrElse
           RenderBackendStartup.Requested <> RenderBackend.Direct3D12 Then Return
        If host.Visible Then
            D3D_V5Presentation.RequestPresentationTree(host)
        ElseIf D3D_V5Presentation.IsRendering OrElse IsBatchActive OrElse renderingOwner IsNot Nothing Then
            ' The current batch may still be enumerating slots or recording a command list.
            host.BeginInvoke(New MethodInvoker(Sub()
                If Not host.Visible Then HostVisibilityChanged(host, EventArgs.Empty)
            End Sub))
        Else
            D3D_V5Presentation.ReleaseHiddenSubtreeResources(host, keepPage:=True)
        End If
    End Sub

    Private Sub VisibilityChanged(sender As Object, e As EventArgs)
        Dim owner = DirectCast(sender, Control)
        If owner.Visible AndAlso owner.IsHandleCreated AndAlso Not owner.IsDisposed Then
            RequestPresentation(owner)
        ElseIf Not owner.Visible Then
            D3D_V5Presentation.ReleaseHiddenSubtreeResources(owner)
        End If
    End Sub

    Friend Sub ReleaseOptionalCaches()
        If group Is Nothing OrElse ownerThread <> Environment.CurrentManagedThreadId OrElse
           D3D_V5Presentation.IsRendering OrElse D3D_RenderUpdate.IsActive OrElse RenderBackendSwitching.InTransition Then Return
        D3D_GpuCache.ReleaseOptionalCaches()
        group.TrimCompletedUploads(releaseAll:=True)
    End Sub

    Friend Sub ReleaseHiddenSubtreeResources(root As Control, keepPage As Boolean)
        If root Is Nothing OrElse group Is Nothing OrElse D3D_V5Presentation.IsRendering Then Return
        Dim retirements As New List(Of Action)()
        For Each pair In presenters.ToArray()
            Dim owner = pair.Key
            If owner.Visible OrElse owner.IsDisposed OrElse Not D3D_ControlTreeWalker.IsDescendantOrSelf(owner, root) Then Continue For
            Dim presenter = pair.Value
            If presenter.RetainedContent IsNot Nothing AndAlso (keepPage OrElse D3D12_BackgroundDependencies.HasVisibleConsumers(owner)) Then
                ParkPresenter(presenter, retirements)
            Else
                ReleasePresenter(owner)
            End If
        Next
        RetireFrameResources(retirements)
        If Not D3D_RenderUpdate.IsActive Then D3D_GpuCache.TrimToBudget(immediate:=True)
    End Sub

    Private Sub ParkPresenter(presenter As D3D12_CompositionPresenter, retirements As List(Of Action))
        DetachAtlas(presenter)
        presenter.Park(retirements)
    End Sub

    Private Sub RetireFrameResources(retirements As List(Of Action))
        If retirements.Count = 0 Then Return
        group.RetireSubmittedResources(Sub()
                                 For Each release In retirements
                                     release()
                                 Next
                             End Sub)
    End Sub

    Friend Sub SuspendPresentation(owner As Control)
        If owner Is renderingOwner Then
            releaseRenderingOwner = True
        Else
            ReleasePresenter(owner)
        End If
    End Sub

    Private Sub ParentChanged(sender As Object, e As EventArgs)
        D3D_V5Presentation.RequestPresentationTree(DirectCast(sender, Control))
    End Sub

    Private Sub HandleDestroyed(sender As Object, e As EventArgs)
        SuspendPresentation(DirectCast(sender, Control))
    End Sub

    Private Sub ReleasePresenter(owner As Control, Optional notifyConsumers As Boolean = True)
        ownerRetries.Remove(owner)
        Dim presenter = FindPresenter(owner)
        If presenter Is Nothing Then Return
        D3D12_BackgroundDependencies.Remove(owner)
        presenters.Remove(owner)
        RemoveHandler owner.Invalidated, AddressOf InvalidatePaint
        RemoveHandler owner.VisibleChanged, AddressOf VisibilityChanged
        RemoveHandler owner.HandleDestroyed, AddressOf HandleDestroyed
        RemoveHandler owner.ParentChanged, AddressOf ParentChanged
        DetachAtlas(presenter)
        presenter.Dispose()
        If notifyConsumers Then D3D12_BackgroundDependencies.SourceChanged(owner)
    End Sub
End Module
