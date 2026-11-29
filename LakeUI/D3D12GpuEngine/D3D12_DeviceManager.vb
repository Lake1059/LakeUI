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
    End Class

    ' Bound command allocator residency while keeping a useful number of frames in flight.
    Private Const MaxInFlightCommandAllocators As Integer = 32
    Private ReadOnly _syncRoot As New Object()
    Private ReadOnly _allocatorPoolLock As New Object()
    Private ReadOnly _allocatorPool As New List(Of CommandAllocatorSlot)()
    Private ReadOnly _requestedAdapterLuid As Nullable(Of Vortice.Luid)
    Private _allocatorPoolCursor As Integer
    Private _activeAllocator As CommandAllocatorSlot
    Private _factory As IDXGIFactory4
    Private _adapter As IDXGIAdapter1
    Private _device As ID3D12Device
    Private _directQueue As ID3D12CommandQueue
    Private _fence As ID3D12Fence
    Private _fenceEvent As EventWaitHandle
    Private _generation As Integer
    Private _nextFenceValue As Long
    Private _lastWaitRegistration As Long
    Private _disposed As Boolean

    Friend Sub New()
    End Sub

    Friend Sub New(adapterLuid As Vortice.Luid)
        _requestedAdapterLuid = adapterLuid
    End Sub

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

                _device = D3D12.D3D12CreateDevice(Of ID3D12Device)(_adapter, Vortice.Direct3D.FeatureLevel.Level_11_0)
                Dim queueDescription As New CommandQueueDescription(CommandListType.Direct)
                _directQueue = _device.CreateCommandQueue(Of ID3D12CommandQueue)(queueDescription)
                _fence = _device.CreateFence(Of ID3D12Fence)(0UL, FenceFlags.None)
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
    Friend Interface IFenceUpload
        ReadOnly Property UploadFence As Long
        ReadOnly Property LastUploadUse As Long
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
        If uploadCleanupTimer Is Nothing Then
            uploadCleanupTimer = New Global.System.Windows.Forms.Timer With {.Interval = 250}
            AddHandler uploadCleanupTimer.Tick, AddressOf ReleaseCompletedUploads
        End If
        If Not uploadCleanupTimer.Enabled Then uploadCleanupTimer.Start()
    End Sub

    Friend Sub UntrackUploads(frame As IFenceUpload)
        uploadsInFlight.Remove(frame)
        If uploadsInFlight.Count = 0 Then uploadCleanupTimer?.Stop()
    End Sub

    Private Sub ReleaseCompletedUploads(sender As Object, e As EventArgs)
        If D3D_V5Presentation.IsRendering OrElse RequiresRecovery Then Return
        Dim completed = _fence.CompletedValue
        Dim now = Environment.TickCount64
        uploadsInFlight.RemoveWhere(Function(frame)
                                        If CULng(frame.UploadFence) > completed OrElse now - frame.LastUploadUse < 500 Then Return False
                                        frame.ReleaseIdleUploads()
                                        Return True
                                    End Function)
        If uploadsInFlight.Count = 0 Then uploadCleanupTimer.Stop()
    End Sub

    Friend Function Submit(commands As ID3D12GraphicsCommandList, Optional defer As Boolean = False) As Long
        CheckDevice()
        If defer Then
            If pendingFence = 0 Then pendingFence = Interlocked.Increment(_nextFenceValue)
            pendingLists.Add(commands)
            Return pendingFence
        End If
        If pendingFence <> 0 Then
            Dim combinedFence = pendingFence
            pendingLists.Add(commands)
            FlushSubmissions()
            Return combinedFence
        End If
        Dim value = Interlocked.Increment(_nextFenceValue)
        submittedLists(0) = commands
        Try
            ExecuteAndSignal(submittedLists, value)
        Finally
            submittedLists(0) = Nothing
        End Try
        Return value
    End Function

    Friend Sub BeforeListReset(list As ID3D12GraphicsCommandList)
        If pendingLists.Contains(list) Then FlushSubmissions()
    End Sub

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
            ExecuteAndSignal(commands, pendingFence)
        Finally
            Array.Clear(commands)
            pendingLists.Clear()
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

    Friend Function AcquireCommandAllocator() As ID3D12CommandAllocator
        EnsureCreated()
        Dim slot As CommandAllocatorSlot = Nothing
        SyncLock _allocatorPoolLock
            If _activeAllocator IsNot Nothing Then Throw New InvalidOperationException("A DX12 command allocator is already recording.")
            Dim completedFence = _fence.CompletedValue
            For offset = 0 To _allocatorPool.Count - 1
                Dim index = (_allocatorPoolCursor + offset) Mod _allocatorPool.Count
                Dim candidate = _allocatorPool(index)
                If candidate.LastFence = 0 OrElse CULng(candidate.LastFence) <= completedFence Then
                    slot = candidate
                    _allocatorPoolCursor = (index + 1) Mod _allocatorPool.Count
                    Exit For
                End If
            Next
            If slot Is Nothing Then
                If _allocatorPool.Count < MaxInFlightCommandAllocators Then
                    slot = New CommandAllocatorSlot With {
                        .Allocator = _device.CreateCommandAllocator(Of ID3D12CommandAllocator)(CommandListType.Direct)
                    }
                    _allocatorPool.Add(slot)
                    _allocatorPoolCursor = _allocatorPool.Count Mod MaxInFlightCommandAllocators
                Else
                    slot = _allocatorPool(_allocatorPoolCursor)
                    _allocatorPoolCursor = (_allocatorPoolCursor + 1) Mod MaxInFlightCommandAllocators
                End If
            End If
            _activeAllocator = slot
        End SyncLock

        Try
            If Not WaitForFence(slot.LastFence, FrameWait) Then Throw New TimeoutException("A shared DX12 command allocator is still in flight.")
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
            _activeAllocator = Nothing
        End SyncLock
    End Sub

    Friend Sub CancelCommandAllocator()
        SyncLock _allocatorPoolLock
            If _activeAllocator Is Nothing Then Return
            _activeAllocator = Nothing
        End SyncLock
    End Sub

    ' The queue and fence references also keep the retired generation alive after a backend switch.
    Friend Sub RetireAfterGpu(release As Action)
        If _device Is Nothing OrElse _directQueue Is Nothing OrElse _fence Is Nothing OrElse IsDeviceRemoved Then
            release()
            Return
        End If
        Try
            FlushSubmissions()
        Catch ex As Exception
            ' If submission became uncertain, the new fence below still protects the retirement.
            System.Diagnostics.Trace.TraceWarning("DX12 retirement submission: {0}", ex.Message)
        End Try
        Dim value = CULng(Interlocked.Increment(_nextFenceValue))
        Dim signaled = _directQueue.Signal(_fence, value).Success
        If (signaled AndAlso _fence.CompletedValue >= value) OrElse IsDeviceRemoved Then
            release()
            Return
        End If
        Dim device = _device.QueryInterface(Of ID3D12Device)()
        Dim queue = _directQueue.QueryInterface(Of ID3D12CommandQueue)()
        ' If the normal signal failed, retry on an independent fence so a late signal cannot move the frame fence backwards.
        Dim fence = If(signaled, _fence.QueryInterface(Of ID3D12Fence)(), device.CreateFence(Of ID3D12Fence)(0, FenceFlags.None))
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

    Friend ReadOnly Property NoiseTexture As ID3D12Resource
        Get
            Return sharedNoise
        End Get
    End Property

    Private sharedNoise As ID3D12Resource

    Friend Sub CacheSubmittedNoise(texture As ID3D12Resource)
        If sharedNoise Is Nothing Then sharedNoise = texture.QueryInterface(Of ID3D12Resource)()
    End Sub

    Private backdropSourceKey As Object
    Private backdropSource As ID3D12Resource
    Private sharedBackdropKey As Object

    Friend Function AcquireBackdropSource(key As Object) As ID3D12Resource
        If Not Equals(backdropSourceKey, key) Then Return Nothing
        Return backdropSource?.QueryInterface(Of ID3D12Resource)()
    End Function

    Friend Sub CacheSubmittedBackdropSource(key As Object, texture As ID3D12Resource)
        If key Is Nothing OrElse Equals(backdropSourceKey, key) Then Return
        Const maxSourceBytes As Long = 32L * 1024 * 1024
        If CLng(texture.Description.Width) * texture.Description.Height * 4L > maxSourceBytes Then Return
        Dim replacement = texture.QueryInterface(Of ID3D12Resource)()
        backdropSource?.Dispose()
        backdropSource = replacement
        backdropSourceKey = key
    End Sub
    Private sharedBackdrop As ID3D12Resource

    Friend Function AcquireBackdrop(key As Object) As ID3D12Resource
        If Not Equals(sharedBackdropKey, key) Then Return Nothing
        Return sharedBackdrop?.QueryInterface(Of ID3D12Resource)()
    End Function

    ' Publish only after execution on the shared DIRECT queue. Every consumer owns a fence-held reference.
    Friend Sub CacheSubmittedBackdrop(key As Object, texture As ID3D12Resource)
        If key Is Nothing OrElse Equals(sharedBackdropKey, key) Then Return
        Dim replacement = texture.QueryInterface(Of ID3D12Resource)()
        sharedBackdrop?.Dispose()
        sharedBackdrop = replacement
        sharedBackdropKey = key
    End Sub

    Private Sub ReleaseResourcesNoLock()
        Dim retired As New List(Of IDisposable)()
        For Each resource In New IDisposable() {floatShapes, floatImages, shapes, images, sharedBackdrop, backdropSource, sharedNoise}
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
        SyncLock _allocatorPoolLock
            _allocatorPool.Clear()
            _activeAllocator = Nothing
            _allocatorPoolCursor = 0
        End SyncLock
        floatShapes = Nothing
        floatImages = Nothing
        shapes = Nothing
        images = Nothing
        sharedBackdrop = Nothing
        sharedBackdropKey = Nothing
        backdropSource = Nothing
        backdropSourceKey = Nothing
        sharedNoise = Nothing
        _fenceEvent?.Dispose()
        _fenceEvent = Nothing
        _fence?.Dispose()
        _fence = Nothing
        _directQueue?.Dispose()
        _directQueue = Nothing
        _device?.Dispose()
        _device = Nothing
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
