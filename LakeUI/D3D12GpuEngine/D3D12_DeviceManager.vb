Imports System.Threading
Imports System.Threading.Tasks
Imports Vortice.Direct3D12
Imports Vortice.Direct3D12.Debug
Imports Vortice.DXGI

''' <summary>
''' 独立的原生 D3D12 设备基础设施。此类型不与 D3D11 绘制入口互通，也不表示完整 DX12 后端已可用。
''' </summary>
Friend NotInheritable Class D3D12_DeviceManager
    Implements IDisposable

    Private NotInheritable Class CommandAllocatorSlot
        Public Allocator As ID3D12CommandAllocator
        Public LastFence As Long
        Public LastUse As Long
    End Class

    ' Bound command allocator residency while keeping a useful number of frames in flight.
    Private Const MaxInFlightCommandAllocators As Integer = 32
    Private ReadOnly _syncRoot As New Object()
    Private ReadOnly _allocatorPoolLock As New Object()
    Private ReadOnly _allocatorPool As New List(Of CommandAllocatorSlot)()
    Private ReadOnly _requestedAdapterLuid As Nullable(Of Vortice.Luid)
    Private _activeAllocator As CommandAllocatorSlot
    Private _factory As IDXGIFactory4
    Private _adapter As IDXGIAdapter1
    Private _memoryBudgetAdapter As IDXGIAdapter3
    Private _device As ID3D12Device
    Private _directQueue As ID3D12CommandQueue
    Private _fence As ID3D12Fence
    Private _fenceEvent As EventWaitHandle
    Private _generation As Integer
    Private _nextFenceValue As Long
    Private _lastWaitRegistration As Long
    Private Const WarmCommandAllocators As Integer = 4
    Friend ReadOnly Textures As New D3D12_TextureCache()
    Friend ReadOnly GlyphHeaps As New D3D12_GlyphHeapPool()
    Private _disposed As Boolean

    Friend Sub New()
    End Sub

    Friend Sub New(adapterLuid As Vortice.Luid)
        _requestedAdapterLuid = adapterLuid
    End Sub

    Friend Function GetAllocationBytes(resource As ID3D12Resource) As Long
        Return CLng(Device.GetResourceAllocationInfo(0UI, resource.Description).SizeInBytes)
    End Function

    Friend Function TryGetVideoMemoryInfo(segment As MemorySegmentGroup, ByRef info As QueryVideoMemoryInfo) As Boolean
        info = Nothing
        If _memoryBudgetAdapter Is Nothing Then Return False
        Try
            info = _memoryBudgetAdapter.QueryVideoMemoryInfo(0UI, segment)
            Return True
        Catch
            Return False
        End Try
    End Function

    Friend ReadOnly Property DeviceGeneration As Integer
        Get
            Return Volatile.Read(_generation)
        End Get
    End Property

    Friend ReadOnly Property AdapterDescription As String
        Get
            EnsureCreated()
            Return _adapter.Description1.Description
        End Get
    End Property

    Friend ReadOnly Property AdapterLuid As Vortice.Luid
        Get
            EnsureCreated()
            Return _adapter.Description1.Luid
        End Get
    End Property

    Friend ReadOnly Property Device As ID3D12Device
        Get
            EnsureCreated()
            Return _device
        End Get
    End Property

    Friend ReadOnly Property DirectQueue As ID3D12CommandQueue
        Get
            EnsureCreated()
            Return _directQueue
        End Get
    End Property

    Friend Sub EnsureCreated()
        If _disposed Then Throw New ObjectDisposedException(NameOf(D3D12_DeviceManager))
        If _device IsNot Nothing Then Return

        SyncLock _syncRoot
            If _device IsNot Nothing Then Return
            If _disposed Then Throw New ObjectDisposedException(NameOf(D3D12_DeviceManager))

            RenderBackendStartup.RequireFactory(RenderBackend.Direct3D12)
            Try
                _factory = Global.Vortice.DXGI.DXGI.CreateDXGIFactory1(Of IDXGIFactory4)()
                If _requestedAdapterLuid.HasValue Then
                    _adapter = _factory.EnumAdapterByLuid(Of IDXGIAdapter1)(_requestedAdapterLuid.Value)
                Else
                    _factory.EnumAdapters1(0, _adapter).CheckError()
                End If
                Try
                    _memoryBudgetAdapter = _adapter.QueryInterface(Of IDXGIAdapter3)()
                Catch
                    _memoryBudgetAdapter = Nothing
                End Try

                _device = D3D12.D3D12CreateDevice(Of ID3D12Device)(_adapter, Vortice.Direct3D.FeatureLevel.Level_11_0)
                Dim queueDescription As New CommandQueueDescription(CommandListType.Direct)
                _directQueue = _device.CreateCommandQueue(Of ID3D12CommandQueue)(queueDescription)
                lastCalibrationAttempt = 0
                _fence = _device.CreateFence(Of ID3D12Fence)(0UL, FenceFlags.None)
                lastSignaledFence = 0UL
                _fenceEvent = New EventWaitHandle(False, EventResetMode.AutoReset)
                _generation = RenderBackendStartup.NextGeneration()
            Catch ex As Exception
                ReleaseResourcesNoLock()
                Throw
            End Try
        End SyncLock
    End Sub

    Friend ReadOnly Property IsDeviceRemoved As Boolean
        Get
            Return _device IsNot Nothing AndAlso _device.DeviceRemovedReason.Failure
        End Get
    End Property

    Friend Sub CheckDevice()
        If _device IsNot Nothing Then _device.DeviceRemovedReason.CheckError()
    End Sub

    Friend Shared ReadOnly FrameWait As TimeSpan = TimeSpan.FromMilliseconds(8)
    Private submissionUncertain As Boolean
    Private ReadOnly pendingLists As New List(Of ID3D12CommandList)(MaxInFlightCommandAllocators)
    Private pendingFence As Long
    Private lastSignaledFence As ULong
    Friend NotInheritable Class SubmissionStamp
        Friend ExecuteQpc As Long
    End Class

    Private ReadOnly pendingStamps As New List(Of SubmissionStamp)()
    Private lastCalibrationAttempt As Long
    Private calibrationGpu As ULong
    Private calibrationQpc As ULong

    Friend Function TryReadClockCalibration(ByRef gpu As ULong, ByRef qpc As ULong) As Boolean
        Dim now = Stopwatch.GetTimestamp()
        If lastCalibrationAttempt = 0 OrElse now - lastCalibrationAttempt >= Stopwatch.Frequency \ 4 Then
            lastCalibrationAttempt = now
            calibrationGpu = 0
            calibrationQpc = 0
            Try
                If Not _directQueue.GetClockCalibration(calibrationGpu, calibrationQpc).Success Then calibrationQpc = 0
            Catch ex As SharpGen.Runtime.SharpGenException
                calibrationQpc = 0
            End Try
        End If
        gpu = calibrationGpu
        qpc = calibrationQpc
        Return qpc <> 0UL
    End Function
    Friend Interface IFenceUpload
        ReadOnly Property UploadFence As Long
        ReadOnly Property LastUploadUse As Long
        Sub ReleaseCompletedReferences()
        Sub ReleaseIdleUploads()
    End Interface

    Private ReadOnly uploadsInFlight As New HashSet(Of IFenceUpload)()
    Private uploadCleanupTimer As Global.System.Windows.Forms.Timer
    Private ReadOnly submittedLists(0) As ID3D12CommandList
    Private ReadOnly batchArrays(MaxInFlightCommandAllocators + 1)() As ID3D12CommandList

    Friend ReadOnly Property RequiresRecovery As Boolean
        Get
            Return submissionUncertain OrElse IsDeviceRemoved
        End Get
    End Property

    Friend Sub TrackUploads(frame As IFenceUpload)
        uploadsInFlight.Add(frame)
        ArmCleanupTimer()
    End Sub

    Private Sub ArmCleanupTimer()
        If uploadCleanupTimer Is Nothing Then
            uploadCleanupTimer = New Global.System.Windows.Forms.Timer With {.Interval = 100}
            AddHandler uploadCleanupTimer.Tick, AddressOf ReleaseCompletedUploads
        End If
        If Not uploadCleanupTimer.Enabled Then uploadCleanupTimer.Start()
    End Sub

    Friend Sub UntrackUploads(frame As IFenceUpload)
        uploadsInFlight.Remove(frame)
        If uploadsInFlight.Count = 0 AndAlso _allocatorPool.Count <= WarmCommandAllocators Then uploadCleanupTimer?.Stop()
    End Sub

    Private Sub ReleaseCompletedUploads(sender As Object, e As EventArgs)
        TrimCompletedUploads(releaseAll:=False)
    End Sub

    ' Never wait for a fence to trim. Outstanding frames stay on the cleanup timer.
    Friend Sub TrimCompletedUploads(releaseAll As Boolean)
        If _fence Is Nothing OrElse D3D_V5Presentation.IsRendering OrElse RequiresRecovery Then Return
        Dim completed = _fence.CompletedValue
        Dim now = Environment.TickCount64
        Dim keepWarmUploads = Not releaseAll AndAlso GlobalOptions.GpuCacheBudgetBytes > 0
        uploadsInFlight.RemoveWhere(Function(frame)
                                        If CULng(frame.UploadFence) > completed Then Return False
                                        frame.ReleaseCompletedReferences()
                                        If keepWarmUploads AndAlso now - frame.LastUploadUse < 500 Then Return False
                                        frame.ReleaseIdleUploads()
                                        Return True
                                    End Function)
        SyncLock _allocatorPoolLock
            If _activeAllocator Is Nothing Then
                For i = _allocatorPool.Count - 1 To If(releaseAll, 0, WarmCommandAllocators) Step -1
                    ' A periodic title/status redraw must not pin an entire startup burst.
                    If (Not releaseAll AndAlso now - _allocatorPool(i).LastUse < 500) OrElse CULng(_allocatorPool(i).LastFence) > completed Then Continue For
                    _allocatorPool(i).Allocator.Dispose()
                    _allocatorPool.RemoveAt(i)
                Next
            End If
            If uploadsInFlight.Count = 0 AndAlso _allocatorPool.Count <= WarmCommandAllocators Then uploadCleanupTimer?.Stop()
        End SyncLock
    End Sub

    Friend Function Submit(commands As ID3D12GraphicsCommandList, Optional defer As Boolean = False,
                           Optional stamp As SubmissionStamp = Nothing) As Long
        CheckDevice()
        If defer Then
            If pendingFence = 0 Then pendingFence = Interlocked.Increment(_nextFenceValue)
            pendingLists.Add(commands)
            If stamp IsNot Nothing Then pendingStamps.Add(stamp)
            ' Submit a chunk before a large first frame exhausts the allocator pool.
            ' Completed allocators can then be reused while later controls record.
            Dim submittedFence = pendingFence
            If pendingLists.Count >= 8 Then FlushSubmissions()
            Return submittedFence
        End If
        If pendingFence <> 0 Then
            Dim combinedFence = pendingFence
            pendingLists.Add(commands)
            If stamp IsNot Nothing Then pendingStamps.Add(stamp)
            FlushSubmissions()
            Return combinedFence
        End If
        Dim value = Interlocked.Increment(_nextFenceValue)
        submittedLists(0) = commands
        Try
            If stamp IsNot Nothing Then stamp.ExecuteQpc = Stopwatch.GetTimestamp()
            ExecuteAndSignal(submittedLists, value)
        Finally
            submittedLists(0) = Nothing
        End Try
        Return value
    End Function

    Friend Sub BeforeListReset(list As ID3D12GraphicsCommandList)
        If pendingLists.Contains(list) Then FlushSubmissions()
    End Sub

    Friend Function SubmitAtlasCopies(before As ID3D12CommandList(), copies As ID3D12CommandList(), after As ID3D12CommandList()) As Long
        CheckDevice()
        FlushSubmissions()
        Dim value = Interlocked.Increment(_nextFenceValue)
        Try
            ' Separate executes delimit the atlas state transitions around the independent copies.
            _directQueue.ExecuteCommandLists(before)
            _directQueue.ExecuteCommandLists(copies)
            _directQueue.ExecuteCommandLists(after)
            SignalFence(value)
            Return value
        Catch
            submissionUncertain = True
            Throw
        End Try
    End Function

    Friend Sub FlushSubmissions()
        If pendingFence = 0 Then Return
        Dim count = pendingLists.Count
        Dim commands = batchArrays(count)
        If commands Is Nothing Then
            commands = New ID3D12CommandList(count - 1) {}
            batchArrays(count) = commands
        End If
        Try
            pendingLists.CopyTo(commands)
            If pendingStamps.Count > 0 Then
                Dim qpc = Stopwatch.GetTimestamp()
                For Each stamp In pendingStamps
                    stamp.ExecuteQpc = qpc
                Next
            End If
            ExecuteAndSignal(commands, pendingFence)
        Finally
            Array.Clear(commands)
            pendingLists.Clear()
            pendingStamps.Clear()
            pendingFence = 0
        End Try
    End Sub

    Private Sub ExecuteAndSignal(lists As ID3D12CommandList(), value As Long)
        Try
            _directQueue.ExecuteCommandLists(lists)
            SignalFence(value)
        Catch
            ' A failed signal does not prove that the execution was rejected.
            submissionUncertain = True
            Throw
        End Try
    End Sub

    Private Sub SignalFence(value As Long)
        _directQueue.Signal(_fence, CULng(value)).CheckError()
        lastSignaledFence = CULng(value)
    End Sub

    Friend Function Signal() As Long
        EnsureCreated()
        CheckDevice()
        FlushSubmissions()
        Dim value = Interlocked.Increment(_nextFenceValue)
        SignalFence(value)
        Return value
    End Function

    Friend Function WaitForFence(value As Long, timeout As TimeSpan) As Boolean
        EnsureCreated()
        CheckDevice()
        If value <= 0 OrElse _fence.CompletedValue >= CULng(value) Then Return True
        If value = pendingFence Then FlushSubmissions()
        If value <> _lastWaitRegistration Then
            _fence.SetEventOnCompletion(CULng(value), _fenceEvent.SafeWaitHandle.DangerousGetHandle()).CheckError()
            _lastWaitRegistration = value
        End If
        Dim elapsed = Stopwatch.StartNew()
        While _fence.CompletedValue < CULng(value)
            Dim remaining = timeout - elapsed.Elapsed
            If remaining <= TimeSpan.Zero Then Return False
            If Not _fenceEvent.WaitOne(remaining) Then
                CheckDevice()
                Return _fence.CompletedValue >= CULng(value)
            End If
            CheckDevice()
        End While
        CheckDevice()
        Return True
    End Function

    Friend Function WaitForIdle(timeout As TimeSpan) As Boolean
        Return WaitForFence(Signal(), timeout)
    End Function

    Friend Function IsFenceComplete(value As Long) As Boolean
        CheckDevice()
        If value <= 0 OrElse _fence.CompletedValue >= CULng(value) Then Return True
        If value = pendingFence Then FlushSubmissions()
        Return _fence.CompletedValue >= CULng(value)
    End Function

    Friend Function TryAcquireCommandAllocator(allowWait As Boolean) As ID3D12CommandAllocator
        EnsureCreated()
        Dim slot As CommandAllocatorSlot = Nothing
        SyncLock _allocatorPoolLock
            If _activeAllocator IsNot Nothing Then Throw New InvalidOperationException("A DX12 command allocator is already recording.")
            Dim completedFence = _fence.CompletedValue
            Dim oldest As CommandAllocatorSlot = Nothing
            For Each candidate In _allocatorPool
                If CULng(candidate.LastFence) <= completedFence Then
                    slot = candidate
                    Exit For
                End If
                If oldest Is Nothing OrElse candidate.LastFence < oldest.LastFence Then oldest = candidate
            Next
            If slot Is Nothing Then
                If _allocatorPool.Count < MaxInFlightCommandAllocators Then
                    slot = New CommandAllocatorSlot With {
                        .Allocator = _device.CreateCommandAllocator(Of ID3D12CommandAllocator)(CommandListType.Direct)
                    }
                    _allocatorPool.Add(slot)
                Else
                    slot = oldest
                End If
            End If
            _activeAllocator = slot
        End SyncLock

        Try
            If Not If(allowWait, WaitForFence(slot.LastFence, FrameWait), IsFenceComplete(slot.LastFence)) Then
                CancelCommandAllocator()
                Return Nothing
            End If
            slot.Allocator.Reset()
            slot.LastFence = 0
            Return slot.Allocator
        Catch
            CancelCommandAllocator()
            Throw
        End Try
    End Function

    Friend Sub CompleteCommandAllocator(fenceValue As Long)
        SyncLock _allocatorPoolLock
            If _activeAllocator Is Nothing Then Throw New InvalidOperationException("No DX12 command allocator is recording.")
            _activeAllocator.LastFence = fenceValue
            _activeAllocator.LastUse = Environment.TickCount64
            _activeAllocator = Nothing
            If _allocatorPool.Count > WarmCommandAllocators Then ArmCleanupTimer()
        End SyncLock
    End Sub

    Friend Sub CancelCommandAllocator()
        SyncLock _allocatorPoolLock
            If _activeAllocator Is Nothing Then Return
            _activeAllocator = Nothing
        End SyncLock
    End Sub

    Private resourceRetirements As D3D12_ResourceRetirements
    Private ReadOnly _fallbackRetirementGate As New Object()
    Private _fallbackRetirementTail As Task = Task.CompletedTask

    ' Only use this for resources referenced exclusively by manager-submitted command lists.
    Friend Sub RetireSubmittedResources(release As Action)
        RetireAfterGpuCore(release, reuseSubmissionFence:=True)
    End Sub

    Friend Sub RetireAfterGpu(release As Action)
        RetireAfterGpuCore(release, reuseSubmissionFence:=False)
    End Sub

    Private Sub RetireAfterGpuCore(release As Action, reuseSubmissionFence As Boolean)
        If _device Is Nothing OrElse _directQueue Is Nothing OrElse _fence Is Nothing OrElse IsDeviceRemoved Then
            RetireOnWorkerThread(release)
            Return
        End If
        Try
            FlushSubmissions()
        Catch ex As Exception
            ' If submission became uncertain, the new fence below still protects the retirement.
            System.Diagnostics.Trace.TraceWarning("DX12 retirement submission: {0}", ex.Message)
            reuseSubmissionFence = False
        End Try
        If reuseSubmissionFence AndAlso Not submissionUncertain Then
            RetireAtFence(lastSignaledFence, release)
            Return
        End If
        Dim value = CULng(Interlocked.Increment(_nextFenceValue))
        Dim signaled = _directQueue.Signal(_fence, value).Success
        If signaled Then
            lastSignaledFence = value
            RetireAtFence(value, release)
            Return
        End If
        If IsDeviceRemoved Then
            RetireOnWorkerThread(release)
            Return
        End If
        Dim device = _device.QueryInterface(Of ID3D12Device)()
        Dim queue = _directQueue.QueryInterface(Of ID3D12CommandQueue)()
        ' If the normal signal failed, retry on an independent fence so a late signal cannot move the frame fence backwards.
        Dim fence = device.CreateFence(Of ID3D12Fence)(0, FenceFlags.None)
        Dim retirement As Task = Task.Run(Async Function() As Task
                     Using heldDevice = device, heldQueue = queue, heldFence = fence
                         While Not heldDevice.DeviceRemovedReason.Failure
                             If Not signaled Then signaled = heldQueue.Signal(heldFence, value).Success
                             If signaled AndAlso heldFence.CompletedValue >= value Then Exit While
                             Await Task.Delay(25).ConfigureAwait(False)
                         End While
                         release()
                     End Using
                 End Function)
    End Sub

    Private Sub RetireAtFence(value As ULong, release As Action)
        If IsDeviceRemoved Then value = ULong.MaxValue
        If resourceRetirements Is Nothing Then resourceRetirements = New D3D12_ResourceRetirements(_device, _directQueue, _fence)
        resourceRetirements.Enqueue(value, release)
    End Sub

    ' Releases submitted resources off the render/UI thread even when no device generation can track a fence.
    ' Fallback retirements for one manager stay ordered the way the old synchronous path was.
    Private Sub RetireOnWorkerThread(release As Action)
        SyncLock _fallbackRetirementGate
            Dim previous = _fallbackRetirementTail
            _fallbackRetirementTail = Task.Run(Async Function() As Task
                                                   Await previous.ConfigureAwait(False)
                                                   Try
                                                       release()
                                                   Catch ex As Exception
                                                       System.Diagnostics.Trace.TraceWarning("DX12 abandoned resource retirement: {0}", ex.Message)
                                                   End Try
                                               End Function)
        End SyncLock
    End Sub

    Private shapes As D3D12_RectanglePipeline
    Private images As D3D12_ImagePipeline

    Private floatShapes As D3D12_RectanglePipeline
    Private floatImages As D3D12_ImagePipeline

    Friend Function GetShapes(Optional floatTarget As Boolean = False) As D3D12_RectanglePipeline
        If floatTarget Then
            If floatShapes Is Nothing Then floatShapes = New D3D12_RectanglePipeline(Device, Format.R16G16B16A16_Float)
            Return floatShapes
        End If
        If shapes Is Nothing Then shapes = New D3D12_RectanglePipeline(Device)
        Return shapes
    End Function

    Friend Function GetImages(Optional floatTarget As Boolean = False) As D3D12_ImagePipeline
        If floatTarget Then
            If floatImages Is Nothing Then floatImages = New D3D12_ImagePipeline(Device, Format.R16G16B16A16_Float)
            Return floatImages
        End If
        If images Is Nothing Then images = New D3D12_ImagePipeline(Device)
        Return images
    End Function

    Friend Function SuspendForSwitch() As Boolean
        If _disposed OrElse _device Is Nothing OrElse RequiresRecovery Then Return False
        uploadCleanupTimer?.Stop()
        uploadsInFlight.Clear()
        ReleaseResourcesNoLock(keepQueue:=True)
        _generation = RenderBackendStartup.NextGeneration()
        Return True
    End Function

    Friend Function CanResume() As Boolean
        Return Not _disposed AndAlso Not RequiresRecovery AndAlso CBool(_factory.IsCurrent)
    End Function

    Private Sub ReleaseResourcesNoLock(Optional keepQueue As Boolean = False)
        Dim retired As New List(Of IDisposable)()
        For Each resource In New IDisposable() {floatShapes, floatImages, shapes, images}
            If resource IsNot Nothing Then retired.Add(resource)
        Next
        SyncLock _allocatorPoolLock
            For Each slot In _allocatorPool
                If slot.Allocator IsNot Nothing Then retired.Add(slot.Allocator)
            Next
        End SyncLock
        Dim retiredResources = retired.ToArray()
        RetireAfterGpu(Sub()
                           For Each resource In retiredResources
                               resource.Dispose()
                           Next
                       End Sub)
        resourceRetirements?.Close()
        resourceRetirements = Nothing
        SyncLock _allocatorPoolLock
            _allocatorPool.Clear()
            _activeAllocator = Nothing
        End SyncLock
        floatShapes = Nothing
        floatImages = Nothing
        shapes = Nothing
        images = Nothing
        Textures.ReleaseAll()
        If keepQueue Then Return
        _fenceEvent?.Dispose()
        _fenceEvent = Nothing
        _fence?.Dispose()
        _fence = Nothing
        _directQueue?.Dispose()
        _directQueue = Nothing
        _device?.Dispose()
        _device = Nothing
        _memoryBudgetAdapter?.Dispose()
        _memoryBudgetAdapter = Nothing
        _adapter?.Dispose()
        _adapter = Nothing
        _factory?.Dispose()
        _factory = Nothing
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        SyncLock _syncRoot
            If _disposed Then Return
            _disposed = True
            uploadCleanupTimer?.Dispose()
            uploadsInFlight.Clear()
            ReleaseResourcesNoLock()
        End SyncLock
        GC.SuppressFinalize(Me)
    End Sub
End Class
