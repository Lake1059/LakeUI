Imports System.Numerics
Imports Vortice.Direct3D12
Imports Vortice.DXGI
Imports Vortice.Mathematics

' A view stores only a crop of its producer and an optional analytic tint.
Friend Structure D3D12_PanelOverlay
    Friend Ink As Color4
    Friend Radius As Single
    Friend Corners As Integer

    Friend Sub Draw(pipeline As D3D12_RectanglePipeline, list As ID3D12GraphicsCommandList, rtv As CpuDescriptorHandle,
                    size As Size, bounds As Rectangle, clip As Rectangle, scale As Integer)
        Dim count As Integer
        Dim quad = pipeline.RectangleVertices(count)
        pipeline.RecordDraw(list, quad, count, size, clip, bounds, rtv, Ink, Ink, 0, 1, Radius, 0, False, Corners,
                            False, 0, Nothing, Nothing, scale, D3D12_GeometryKind.Legacy, Nothing, Nothing)
    End Sub
End Structure

Friend Interface ID3D12ParentView
    ReadOnly Property CanShareParent As Boolean
End Interface

''' <summary>Retains a DX12 control surface for a slot in its host window atlas.</summary>
Friend NotInheritable Class D3D12_CompositionPresenter
    Implements IDisposable, D3D_IRenderCacheOwner, D3D_IRenderCachePriority, D3D_IOptionalRenderCacheOwner

    Private NotInheritable Class BackBufferFrame
        Implements D3D12_DeviceManager.IFenceUpload
        Public Resource As ID3D12Resource
        Public Rtv As CpuDescriptorHandle
        Public FenceValue As Long
        Public TimedRecordingQpc As Long
        Public ReadyQpc As Long
        Public Submission As D3D12_DeviceManager.SubmissionStamp
        Public ReadOnly Uploads As New List(Of IDisposable)()
        Public ReadOnly UploadArena As New D3D12_UploadArena()
        Public ReadOnly DescriptorArena As New D3D12_DescriptorArena()
        Public LastUse As Long

        Private ReadOnly Property UploadFence As Long Implements D3D12_DeviceManager.IFenceUpload.UploadFence
            Get
                Return FenceValue
            End Get
        End Property

        Private ReadOnly Property LastUploadUse As Long Implements D3D12_DeviceManager.IFenceUpload.LastUploadUse
            Get
                Return LastUse
            End Get
        End Property

        Private Sub ReleaseCompletedReferences() Implements D3D12_DeviceManager.IFenceUpload.ReleaseCompletedReferences
            ReleaseFrameUpload(Me)
        End Sub

        Private Sub ReleaseIdleUploads() Implements D3D12_DeviceManager.IFenceUpload.ReleaseIdleUploads
            UploadArena.Dispose()
            DescriptorArena.Dispose()
        End Sub
    End Class

    Private ReadOnly stagedTextures As New Dictionary(Of Object, (Texture As ID3D12Resource, Family As Object))()
    Private ReadOnly backdropOutputFamily As New Object()
    Private ReadOnly backdropCropFamily As New Object()
    ' One color value per presenter, never an image, byte array or device allocation.
    Private lastSolidImage As (Identity As Object, Revision As Integer)
    Private lastSolidColor As Color4
    Private ReadOnly _ownerThread As Integer = Environment.CurrentManagedThreadId
    Private targetBytes As Long
    Private resolvedBytes As Long
    Private parkedBytes As Long
    Private lastSurfaceUse As Long
    ' A true draw gets a globally unique revision. Re-presenting a parked texture
    ' only changes its LRU tick. A parked view must not pin the producer texture.
    Private contentRevision As Long
    Private parkedViewRevision As Long
    Private parkedViewOffset As Point
    Private parkedViewOverlay As D3D12_PanelOverlay
    Private lastGlyphUse As Long
    Private glyphPageBytes As Long
    Private submittedPageCount As Integer
    Private Const BufferCount As Integer = 2
    Private ReadOnly _owner As Control
    Private ReadOnly _deviceManager As D3D12_DeviceManager
    Private _recordingAllocator As ID3D12CommandAllocator
    Private _rtvHeap As ID3D12DescriptorHeap
    Private _commandList As ID3D12GraphicsCommandList
    Private imagePipeline As D3D12_ImagePipeline
    Private _rectanglePipeline As D3D12_RectanglePipeline
    Private _frames As BackBufferFrame()
    Private frameTiming As D3D12_TimestampReadback
    Private frameTimingUnavailable As Boolean
    Private recordingTiming As Boolean
    Private contentPublished As Boolean
    Friend Property FrameClip As Drawing.Rectangle
    Private collectingGlyphs As D3D12_ImagePipeline.GlyphBatch
    Private glyphs As New Dictionary(Of Object, D3D12_ImagePipeline.GlyphBatch)()
    Private glyphPages As New List(Of D3D12_GlyphPage)()
    Private glyphBytes As Long
    Private ReadOnly unpublishedGlyphs As New List(Of Object)()

    Private recordingFrame As BackBufferFrame
    Private solidConstants As Single()
    Private solidCount As Integer
    Private recordedRegion As Rectangle
    Private _rtvIncrement As Integer
    Private _handle As IntPtr
    Private _size As Size
    Private resizeRetirementPending As Integer
    Private _disposed As Boolean
    Friend Property PendingDamage As Rectangle
    Private parkedContent As ID3D12Resource
    Friend Property ChromeKey As Object
    Private titleBase As ID3D12Resource
    Private titleBaseKey As Object
    Private pendingTitleKey As Object
    Private titleRegion, titleOpaque As Rectangle
    Private titleBytes As Long
    Private _renderCount As Long
    Private _framePublishedToAtlas As Boolean
    Friend Property Atlas As D3D12_WindowAtlas
    Private slotIndex As Integer
    Friend Property SampleScale As Integer = 1
    Friend Property FloatTarget As Boolean
    Private _floatOutput As Boolean
    Friend ReadOnly Property FloatOutput As Boolean
        Get
            Return _floatOutput
        End Get
    End Property
    Private resolved As ID3D12Resource
    Private resolveHeap As ID3D12DescriptorHeap
    Private designerReadback As ID3D12Resource

    Private Function RequestedScale() As Integer
        Return Math.Clamp(GlobalOptions.GetEffectiveSsaaScale(CInt(If(TryCast(_owner, D3D_ISuperSamplingSource)?.SuperSamplingScale, GlobalOptions.SuperSamplingScaleEnum.OFF))), 1, 4)
    End Function

    Private Function RequestedFloatOutput() As Boolean
        ' The WinForms designer DC takes SDR pixels. Still render in FP16 and resolve on the GPU.
        If RenderBackendStartup.IsDesignerPreview Then Return False
        Return If(TryCast(_owner, D3D_IFloatPresentationSource)?.UseFloatPresentation, False)
    End Function

    Private Function RequestedFloat() As Boolean
        Return If(TryCast(_owner, D3D_IFloatRenderingSource)?.UseFloatRendering, False) OrElse If(TryCast(_owner, D3D_IFloatPresentationSource)?.UseFloatPresentation, False)
    End Function

    Friend ReadOnly Property OwnerControl As Control
        Get
            Return _owner
        End Get
    End Property

    Friend ReadOnly Property WindowHandle As IntPtr
        Get
            Return _handle
        End Get
    End Property

    Friend ReadOnly Property BufferSize As Size
        Get
            Return _size
        End Get
    End Property

    Friend ReadOnly Property RenderCount As Long
        Get
            Return _renderCount
        End Get
    End Property

    Friend Sub New(owner As Control, deviceManager As D3D12_DeviceManager)
        _owner = owner
        _deviceManager = deviceManager
        _handle = owner.Handle
        _size = New Size(owner.ClientSize.Width, owner.ClientSize.Height)
        SampleScale = RequestedScale()
        FloatTarget = RequestedFloat()
        _floatOutput = RequestedFloatOutput()
        D3D_GpuCache.Register(Me)
    End Sub

    Friend Function MatchesOwner() As Boolean
        Return _size = New Size(_owner.ClientSize.Width, _owner.ClientSize.Height) AndAlso SampleScale = RequestedScale() AndAlso
            FloatTarget = RequestedFloat() AndAlso FloatOutput = RequestedFloatOutput()
    End Function

    Friend Function TryResize() As Boolean
        If MatchesOwner() Then Return True
        ' Keep at most one retired resize target per presenter while the GPU is behind.
        If Not RenderBackendSwitching.InTransition AndAlso Threading.Volatile.Read(resizeRetirementPending) <> 0 Then
            _deviceManager.CheckDevice()
            Return False
        End If
        If _frames IsNot Nothing Then
            Dim release = TakeFrameResources(keepGlyphs:=SampleScale = RequestedScale() AndAlso FloatTarget = RequestedFloat())
            Threading.Interlocked.Increment(resizeRetirementPending)
            _deviceManager.RetireSubmittedResources(Sub()
                                                        Try
                                                            release()
                                                        Finally
                                                            Threading.Interlocked.Decrement(resizeRetirementPending)
                                                        End Try
                                                    End Sub)
        End If
        ReleaseParkedContent()
        parkedViewRevision = 0
        _framePublishedToAtlas = False
        SampleScale = RequestedScale()
        FloatTarget = RequestedFloat()
        Dim nextFloatOutput = RequestedFloatOutput()
        If _floatOutput <> nextFloatOutput Then
            _floatOutput = nextFloatOutput
            Atlas?.UpdateOutputFormat(Me)
        End If
        _size = New Size(_owner.ClientSize.Width, _owner.ClientSize.Height)
        Return True
    End Function

    Friend Property ViewParent As D3D12_CompositionPresenter
    Friend Property ViewOffset As Point
    Friend Property ViewOverlay As D3D12_PanelOverlay

    ' The extra COM reference keeps the previous crop valid until a resize or rebind
    ' is submitted. Never use a mutable view as an independently parked snapshot.
    Friend Function TryShareParent(damage As Rectangle) As Boolean
        If Atlas Is Nothing OrElse SampleScale <> 1 OrElse FloatTarget OrElse Not DirectCast(_owner, ID3D12ParentView).CanShareParent Then Return False
        Dim parent = D3D12StartupDispatch.FindPresenter(_owner.Parent)
        If parent Is Nothing OrElse parent.Atlas IsNot Atlas OrElse parent.ViewParent IsNot Nothing OrElse
           parent.FloatTarget OrElse parent.SampleScale <> 1 OrElse Not parent.MatchesOwner() OrElse
           parent.RetainedContent Is Nothing OrElse Not D3D12_BackgroundDependencies.Accept(_owner, _owner.Parent) Then Return False
        Dim offset = _owner.Parent.PointToClient(_owner.PointToScreen(Point.Empty))
        Dim region As New Rectangle(offset, _owner.ClientSize)
        If Not _owner.Parent.ClientRectangle.Contains(region) Then Return False
        Dim panel = TryCast(_owner, ModernPanel)
        Dim overlay As D3D12_PanelOverlay = If(panel Is Nothing, Nothing, panel.GetViewOverlay())
        If overlay.Ink.A > 0 AndAlso Not Atlas.CanCompositeOverlay Then Return False
        Dim frame = D3D12_BackgroundDependencies.NextFrame()
        D3D12_BackgroundDependencies.Sample(_owner, _owner.Parent, frame, region, New Point(-offset.X, -offset.Y), True, inheritedClient:=True)
        D3D12_BackgroundDependencies.EndFrame(_owner, frame, True)
        Dim changedMode = (overlay.Ink.A > 0) <> (ViewOverlay.Ink.A > 0) OrElse
                          (overlay.Radius > 0) <> (ViewOverlay.Radius > 0)
        Dim samePixels = parkedViewRevision <> 0 AndAlso parkedViewRevision = parent.contentRevision AndAlso
                         parkedViewOffset = offset AndAlso parkedViewOverlay.Ink.Equals(overlay.Ink) AndAlso
                         parkedViewOverlay.Radius = overlay.Radius AndAlso parkedViewOverlay.Corners = overlay.Corners
        parkedViewRevision = 0
        If changedMode OrElse ViewParent IsNot parent OrElse ViewOffset <> offset OrElse parkedContent Is Nothing OrElse
           parkedContent.NativePointer <> parent.RetainedContent.NativePointer Then
            If _frames IsNot Nothing Then _deviceManager.RetireSubmittedResources(TakeFrameResources())
            ReleaseParkedContent()
            parkedContent = parent.RetainedContent.QueryInterface(Of ID3D12Resource)()
            ViewParent = parent
            ViewOffset = offset
            Atlas.ViewChanged(Me)
            ' A new slot needs a full copy, but unchanged pixels do not invalidate descendants.
            If Not samePixels Then damage = _owner.ClientRectangle
            InvalidatePublication()
        End If
        ViewOverlay = overlay
        If Not HasPublishedFrame Then
            StageRetainedContent()
        ElseIf overlay.Ink.A > 0 AndAlso Not damage.IsEmpty Then
            ' The base comes from the producer, but this visual owns its blended atlas area.
            Atlas.Stage(Me, damage)
        End If
        _renderCount += 1
        If Not damage.IsEmpty Then D3D12_BackgroundDependencies.SourceChanged(_owner, damage)
        Return True
    End Function

    Friend Sub Park(retirements As List(Of Action))
        _framePublishedToAtlas = False
        If ViewParent IsNot Nothing AndAlso Not D3D12_BackgroundDependencies.HasVisibleConsumers(_owner) Then
            parkedViewRevision = ViewParent.contentRevision
            parkedViewOffset = ViewOffset
            parkedViewOverlay = ViewOverlay
            ReleaseParkedContent()
        End If
        If _frames Is Nothing Then Return ' Already snapshot-only (or never drew).
        If contentPublished Then
            parkedContent = RetainedContent.QueryInterface(Of ID3D12Resource)()
            parkedBytes = If(resolved IsNot Nothing, resolvedBytes, targetBytes)
        End If
        retirements.Add(TakeFrameResources())
    End Sub

    Friend Sub StageRetainedContent()
        lastSurfaceUse = D3D_GpuCache.NextTick()
        Atlas.Stage(Me, New Rectangle(Point.Empty, New Drawing.Size(_size.Width, _size.Height)))
    End Sub

    Private Sub ReleaseParkedContent()
        Dim texture = parkedContent
        If texture Is Nothing Then Return
        parkedContent = Nothing
        If ViewParent IsNot Nothing Then
            ViewParent = Nothing
            ViewOffset = Point.Empty
            ViewOverlay = Nothing
            Atlas?.ViewChanged(Me)
        End If
        parkedBytes = 0
        _deviceManager.RetireSubmittedResources(AddressOf texture.Dispose)
    End Sub

    Private Sub RenderClearRegion(color As Color4, requestedRegion As Rectangle)
        If _disposed Then Throw New ObjectDisposedException(NameOf(D3D12_CompositionPresenter))
        If _owner.IsDisposed OrElse Not _owner.IsHandleCreated OrElse _owner.Handle <> _handle Then
            Throw New InvalidOperationException("The target HWND changed during presenter lifetime.")
        End If

        Dim region = Rectangle.Intersect(New Rectangle(0, 0, _size.Width, _size.Height), requestedRegion)
        If region.Width <= 0 OrElse region.Height <= 0 Then Return

        _commandList.ClearRenderTargetView(recordingFrame.Rtv, color, {
            New Vortice.RawRect(region.Left * SampleScale, region.Top * SampleScale, region.Right * SampleScale, region.Bottom * SampleScale)
        })
    End Sub

    ' An atlas presenter has a persistent render target shared by both command allocator slots.
    Friend Function TryRenderFrame(draw As Action(Of D3D12_PaintContext), dirty As Rectangle, allowWait As Boolean) As Boolean
        ArgumentNullException.ThrowIfNull(draw)
        Dim context As D3D12_PaintContext = Nothing
        Dim success As Boolean
        Dim traceFrame = D3D_FrameTimeline.Log.IsEnabled()
        If traceFrame Then D3D_FrameTimeline.Log.RenderStarted(_handle.ToInt64(), 0, Stopwatch.GetTimestamp())
        Try
            If Not TryBeginRecording(traceFrame AndAlso TypeOf _owner Is ModernTextBox, allowWait) Then Return False
            If contentPublished AndAlso Not dirty.IsEmpty Then
                Dim clippedDirty = Rectangle.Intersect(FrameClip, dirty)
                If clippedDirty.Width > 0 AndAlso clippedDirty.Height > 0 Then FrameClip = clippedDirty
            End If
            recordedRegion = FrameClip
            context = New D3D12_PaintContext(Me)
            RenderClearRegion(New Color4(0, 0, 0, 0), recordedRegion)
            draw(context)
            If _owner.IsDisposed OrElse Not _owner.IsHandleCreated OrElse _owner.Handle <> _handle OrElse
               _owner.ClientSize.Width <> _size.Width OrElse _owner.ClientSize.Height <> _size.Height Then
                Throw New InvalidOperationException("The target HWND or client size changed while recording a DX12 frame.")
            End If
            SubmitRecording()
            success = True
            Return True
        Catch
            CancelRecording()
            Throw
        Finally
            Try
                context?.EndFrame(success)
            Finally
                If traceFrame Then D3D_FrameTimeline.Log.RenderFinished(_handle.ToInt64(), 0, Stopwatch.GetTimestamp())
            End Try
        End Try
    End Function

    Private Function TryBeginRecording(traceGpu As Boolean, allowWait As Boolean) As Boolean
        ObjectDisposedException.ThrowIf(_disposed, Me)
        If recordingFrame IsNot Nothing Then Throw New InvalidOperationException("Nested DX12 frames are not supported.")
        If Not _owner.IsHandleCreated OrElse _owner.Handle <> _handle Then Throw New InvalidOperationException("Target HWND changed.")
        Dim needsResources = _frames Is Nothing
        If Not needsResources Then
            Dim previous = _frames(slotIndex)
            If Not If(allowWait, _deviceManager.WaitForFence(previous.FenceValue, D3D12_DeviceManager.FrameWait),
                      _deviceManager.IsFenceComplete(previous.FenceValue)) Then Return False
            If previous.TimedRecordingQpc <> 0 Then
                Dim qpc = previous.TimedRecordingQpc
                previous.TimedRecordingQpc = 0
                If traceGpu Then ReportGpuTiming(previous, qpc)
            End If
            ReleaseFrameUpload(previous)
            previous.UploadArena.Reset()
            previous.DescriptorArena.Reset()
        End If

        ' Reserve an allocator before allocating a new target; busy retries must not allocate and discard one.
        _recordingAllocator = _deviceManager.TryAcquireCommandAllocator(allowWait)
        If _recordingAllocator Is Nothing Then Return False
        Try
            If needsResources Then
                CreateFrameResources(_recordingAllocator)
            Else
                _deviceManager.BeforeListReset(_commandList)
                D3D12_DrawState.EndList(_commandList)
                _commandList.Reset(_recordingAllocator, Nothing)
            End If
        Catch
            _deviceManager.CancelCommandAllocator()
            _recordingAllocator = Nothing
            If needsResources Then TakeFrameResources().Invoke()
            Throw
        End Try
        Dim frame = _frames(slotIndex)
        recordingFrame = frame
        If traceGpu AndAlso frameTiming Is Nothing AndAlso Not frameTimingUnavailable Then
            frameTiming = D3D12_TimestampReadback.TryCreate(_deviceManager, BufferCount)
            frameTimingUnavailable = frameTiming Is Nothing
        End If
        recordingTiming = traceGpu AndAlso frameTiming IsNot Nothing
        If recordingTiming Then frameTiming.BeginSample(_commandList, slotIndex)
        _commandList.ResourceBarrierTransition(frame.Resource, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget)
        FrameClip = _owner.ClientRectangle
        recordedRegion = FrameClip
        Return True
    End Function

    Private Sub ReportGpuTiming(frame As BackBufferFrame, recordedQpc As Long)
        Dim gpuStart As ULong
        Dim duration = frameTiming.ReadNanoseconds(slotIndex, gpuStart)
        If Not duration.HasValue Then Return
        Dim hwnd = _handle.ToInt64()
        D3D_FrameTimeline.Log.TextBoxGpuDrawDuration(hwnd, duration.Value, recordedQpc)
        Dim execute = frame.Submission.ExecuteQpc
        If execute < frame.ReadyQpc OrElse frame.ReadyQpc = 0 Then Return
        D3D_FrameTimeline.Log.TextBoxSubmitDelay(hwnd, execute - frame.ReadyQpc, recordedQpc)
        Dim anchorGpu, anchorQpc As ULong
        If Not _deviceManager.TryReadClockCalibration(anchorGpu, anchorQpc) Then Return
        Dim start = frameTiming.EstimateStartQpc(gpuStart, anchorGpu, anchorQpc)
        If Not start.HasValue OrElse Math.Abs(start.Value - execute) > Stopwatch.Frequency * 2 Then Return
        ' A small negative interval is possible from clock calibration error. Preserve it in the trace.
        D3D_FrameTimeline.Log.TextBoxGpuStartDelay(hwnd, start.Value - execute, recordedQpc)
    End Sub

    ' One bounded, unlabelled caption strip, captured after static chrome and before text.
    ' Both copies run on the same direct queue. A cancelled capture must never become a hit.
    Friend Function TryRestoreTitle(key As Object, ByRef opaque As Rectangle) As Boolean
        If key Is Nothing OrElse FloatTarget OrElse SampleScale <> 1 OrElse GlobalOptions.HDR.Enabled OrElse
           titleBytes > GlobalOptions.GpuCacheBudgetBytes \ 64 OrElse RenderBackendStartup.IsDesignerPreview Then
            If titleBase IsNot Nothing Then DropTitleBase()
            Return False
        End If
        If titleBase Is Nothing Then Return False
        If Not Equals(titleBaseKey, key) OrElse titleRegion <> FrameClip Then
            DropTitleBase()
            Return False
        End If
        Dim target = recordingFrame.Resource
        _commandList.ResourceBarrierTransition(target, ResourceStates.RenderTarget, ResourceStates.CopyDest)
        _commandList.CopyTextureRegion(New TextureCopyLocation(target, 0UI), CUInt(FrameClip.X), CUInt(FrameClip.Y), 0,
                                       New TextureCopyLocation(titleBase, 0UI), Nothing)
        _commandList.ResourceBarrierTransition(target, ResourceStates.CopyDest, ResourceStates.RenderTarget)
        opaque = titleOpaque
        Return True
    End Function

    Friend Sub CaptureTitleBase(key As Object, opaque As Rectangle)
        If FloatTarget OrElse SampleScale <> 1 OrElse GlobalOptions.HDR.Enabled OrElse RenderBackendStartup.IsDesignerPreview Then Return
        Dim desc = ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, CUInt(FrameClip.Width), CUInt(FrameClip.Height), 1, 1)
        Dim bytes = CLng(_deviceManager.Device.GetResourceAllocationInfo(0UI, desc).SizeInBytes)
        If bytes > Math.Min(1024L * 1024, GlobalOptions.GpuCacheBudgetBytes \ 64) Then Return
        FlushSolidRectangles()
        Dim target = recordingFrame.Resource
        titleBase = _deviceManager.Device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.CopyDest)
        titleBytes = bytes
        titleRegion = FrameClip
        titleOpaque = opaque
        _commandList.ResourceBarrierTransition(target, ResourceStates.RenderTarget, ResourceStates.CopySource)
        Dim box As New Vortice.Mathematics.Box(FrameClip.Left, FrameClip.Top, 0, FrameClip.Right, FrameClip.Bottom, 1)
        _commandList.CopyTextureRegion(New TextureCopyLocation(titleBase, 0UI), 0, 0, 0, New TextureCopyLocation(target, 0UI), box)
        _commandList.ResourceBarrierTransition(target, ResourceStates.CopySource, ResourceStates.RenderTarget)
        _commandList.ResourceBarrierTransition(titleBase, ResourceStates.CopyDest, ResourceStates.CopySource)
        pendingTitleKey = key
    End Sub

    Private Sub DropTitleBase()
        Dim old = titleBase
        titleBase = Nothing
        titleBytes = 0
        titleBaseKey = Nothing
        pendingTitleKey = Nothing
        If old IsNot Nothing Then _deviceManager.RetireSubmittedResources(AddressOf old.Dispose)
    End Sub

    Private Sub CancelRecording()
        pendingTitleKey = Nothing
        recordingTiming = False
        solidCount = 0
        If recordingFrame Is Nothing Then
            If _recordingAllocator IsNot Nothing Then
                _deviceManager.CancelCommandAllocator()
                _recordingAllocator = Nothing
            End If
            Return
        End If
        Try
            D3D12_DrawState.EndList(_commandList)
            _commandList.Close()
        Catch ex As Exception
            ' A rejected command list may also fail to close. Preserve the original
            ' failure and always return the shared recording slot to the pool.
            System.Diagnostics.Trace.TraceWarning("DX12 abandoned command list: {0}", ex.Message)
        Finally
            If _recordingAllocator IsNot Nothing Then
                _deviceManager.CancelCommandAllocator()
                _recordingAllocator = Nothing
            End If
        End Try
        stagedTextures.Clear()
        For Each key In unpublishedGlyphs
            Dim batch As D3D12_ImagePipeline.GlyphBatch = Nothing
            If glyphs.Remove(key, batch) Then
                glyphBytes -= batch.EstimatedBytes
                batch.Dispose()
            End If
        Next
        unpublishedGlyphs.Clear()
        ' The placed-page activation was recorded on the abandoned command list.
        For i = glyphPages.Count - 1 To submittedPageCount Step -1
            Dim page = glyphPages(i)
            glyphPageBytes -= page.CacheBytes
            glyphPages.RemoveAt(i)
            page.Dispose()
        Next
        ReleaseFrameUpload(recordingFrame)
        recordingFrame = Nothing
    End Sub

    Private Sub SubmitRecording()
        FlushSolidRectangles()
        Dim frame = recordingFrame
        _commandList.ResourceBarrierTransition(frame.Resource, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource)
        If SampleScale > 1 OrElse (FloatTarget AndAlso Not FloatOutput) Then ResolveFrame(frame)
        If RenderBackendStartup.IsDesignerPreview Then RecordDesignerCopy(If(resolved, frame.Resource))
        Dim timed = recordingTiming
        If timed Then frameTiming.EndSample(_commandList, slotIndex)
        recordingTiming = False
        D3D12_DrawState.EndList(_commandList)
        _commandList.Close()
        recordingFrame = Nothing
        If timed Then
            frame.ReadyQpc = Stopwatch.GetTimestamp()
            If frame.Submission Is Nothing Then frame.Submission = New D3D12_DeviceManager.SubmissionStamp()
            frame.Submission.ExecuteQpc = 0
        End If
        Try
            frame.FenceValue = _deviceManager.Submit(_commandList, defer:=D3D12StartupDispatch.IsRecordingBatch,
                                                     stamp:=If(timed, frame.Submission, Nothing))
        Catch
            ' Do not cancel or reset a potentially in-flight allocator. Retire the group.
            _recordingAllocator = Nothing
            stagedTextures.Clear()
            Throw
        End Try
        If pendingTitleKey IsNot Nothing Then
            titleBaseKey = pendingTitleKey
            pendingTitleKey = Nothing
        End If
        submittedPageCount = glyphPages.Count
        _deviceManager.CompleteCommandAllocator(frame.FenceValue)
        frame.LastUse = Environment.TickCount64
        If frame.Uploads.Count > 0 OrElse frame.UploadArena.HasPages OrElse frame.DescriptorArena.HasPages Then
            _deviceManager.TrackUploads(frame)
        End If
        _recordingAllocator = Nothing
        unpublishedGlyphs.Clear()
        Try
            For Each pair In stagedTextures
                _deviceManager.Textures.Publish(pair.Key, pair.Value.Texture, _deviceManager.Device, pair.Value.Family)
            Next
        Finally
            stagedTextures.Clear()
        End Try
        lastSurfaceUse = D3D_GpuCache.NextTick()
        contentRevision = lastSurfaceUse
        parkedViewRevision = 0
        contentPublished = True
        ReleaseParkedContent()
        slotIndex = 1 - slotIndex
        _renderCount += 1
        If timed OrElse D3D_FrameTimeline.Log.IsEnabled() Then
            Dim qpc = Stopwatch.GetTimestamp()
            If timed Then frame.TimedRecordingQpc = qpc
            D3D_FrameTimeline.Log.FrameRecorded(_handle.ToInt64(), _renderCount, qpc)
        End If
        Atlas?.Stage(Me, recordedRegion)
        ' All copies and draws share the direct queue. Subsequent members of a batch
        ' can sample this revision before the atlas is presented, without a GPU wait.
        D3D12_BackgroundDependencies.SourceChanged(_owner, recordedRegion)
    End Sub

    Friend ReadOnly Property DesignerPitch As Integer
        Get
            Return (_size.Width * 4 + 255) And Not 255
        End Get
    End Property

    ' Record on the producing command list so the regular frame fence also covers the readback.
    Private Sub RecordDesignerCopy(source As ID3D12Resource)
        If designerReadback Is Nothing Then
            designerReadback = _deviceManager.Device.CreateCommittedResource(HeapType.Readback,
                ResourceDescription.Buffer(CULng(DesignerPitch) * CULng(_size.Height)), ResourceStates.CopyDest)
        End If
        Dim layout As New PlacedSubresourceFootPrint With {
            .Footprint = New SubresourceFootPrint With {.Format = Format.B8G8R8A8_UNorm,
                .Width = CUInt(_size.Width), .Height = CUInt(_size.Height), .Depth = 1, .RowPitch = CUInt(DesignerPitch)}}
        _commandList.ResourceBarrierTransition(source, ResourceStates.PixelShaderResource, ResourceStates.CopySource)
        _commandList.CopyTextureRegion(New TextureCopyLocation(designerReadback, layout), 0, 0, 0, New TextureCopyLocation(source, 0UI), Nothing)
        _commandList.ResourceBarrierTransition(source, ResourceStates.CopySource, ResourceStates.PixelShaderResource)
    End Sub

    Friend Function ReadDesignerFrame(pixels As Byte()) As Boolean
        If Not contentPublished OrElse designerReadback Is Nothing Then Return False
        If Not _deviceManager.WaitForFence(_frames(1 - slotIndex).FenceValue, TimeSpan.FromMilliseconds(250)) Then
            D3D_V5Presentation.RequestRenderBatched(_owner, markSurfaceDirty:=False)
            Return False
        End If
        designerReadback.GetData(Of Byte)(pixels.AsSpan(0, DesignerPitch * _size.Height), 0)
        Return True
    End Function

    Private Sub ResolveFrame(frame As BackBufferFrame)
        Dim device = _deviceManager.Device
        If resolved Is Nothing OrElse resolveHeap Is Nothing Then
            Dim format = If(FloatOutput, Vortice.DXGI.Format.R16G16B16A16_Float, Vortice.DXGI.Format.B8G8R8A8_UNorm)
            Dim desc = ResourceDescription.Texture2D(format, CUInt(_size.Width), CUInt(_size.Height), 1, 1, flags:=ResourceFlags.AllowRenderTarget)
            If resolved Is Nothing Then
                resolved = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.PixelShaderResource)
                resolvedBytes = _deviceManager.GetAllocationBytes(resolved)
            End If
            resolveHeap = device.CreateDescriptorHeap(New DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 1))
            device.CreateRenderTargetView(resolved, Nothing, resolveHeap.GetCPUDescriptorHandleForHeapStart())
        End If
        Dim rtv = resolveHeap.GetCPUDescriptorHandleForHeapStart()
        _commandList.ResourceBarrierTransition(resolved, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget)
        ' Each output pixel resolves only the supersamples inside that pixel.
        ' Keep the unaffected portion of both persistent textures intact.
        Dim dirty = recordedRegion
        _commandList.ClearRenderTargetView(rtv, New Color4(0, 0, 0, 0), {New Vortice.RawRect(dirty.Left, dirty.Top, dirty.Right, dirty.Bottom)})
        Dim full As New Rectangle(0, 0, _size.Width, _size.Height)
        _deviceManager.GetImages(FloatOutput).DrawTexture(_commandList, frame.Uploads, rtv, frame.Resource, full, _size, 1, dirty, resolve:=SampleScale, encode:=FloatTarget AndAlso Not FloatOutput, descriptorArena:=frame.DescriptorArena)
        _commandList.ResourceBarrierTransition(resolved, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource)
    End Sub

    Friend ReadOnly Property RetainedContent As ID3D12Resource
        Get
            If Not contentPublished Then Return parkedContent
            Return If(resolved, _frames(0).Resource)
        End Get
    End Property

    Friend ReadOnly Property HasPublishedFrame As Boolean
        Get
            Return Not _disposed AndAlso _framePublishedToAtlas AndAlso _owner.IsHandleCreated AndAlso _handle = _owner.Handle AndAlso
                _size.Width = _owner.ClientSize.Width AndAlso _size.Height = _owner.ClientSize.Height
        End Get
    End Property

    Friend Sub InvalidatePublication()
        _framePublishedToAtlas = False
    End Sub

    Friend Sub AcknowledgeAtlasPublication(timingKey As Long)
        _framePublishedToAtlas = True
        If D3D_FrameTimeline.Log.IsEnabled() Then
            Dim hwnd = _handle.ToInt64()
            Dim qpc = Stopwatch.GetTimestamp()
            D3D_FrameTimeline.Log.FramePublished(hwnd, _renderCount, qpc)
            If timingKey <> 0 Then D3D_FrameTimeline.Log.AtlasMemberPublished(hwnd, timingKey, qpc)
        End If
        RenderBackendSwitching.ObservePublication(_owner)
    End Sub

    Friend Sub DrawSource(source As D3D12_CompositionPresenter, dest As Rectangle, clip As Rectangle)
        FlushSolidRectangles()
        If recordingFrame Is Nothing Then Throw New InvalidOperationException("Drawing requires an open frame.")
        If source._deviceManager IsNot _deviceManager OrElse source.recordingFrame IsNot Nothing Then Return
        clip = Rectangle.Intersect(clip, FrameClip)
        If clip.Width <= 0 OrElse clip.Height <= 0 Then Return
        Dim panelBounds = dest
        If source.ViewParent IsNot Nothing Then
            dest.Offset(-source.ViewOffset.X, -source.ViewOffset.Y)
            dest.Size = New Drawing.Size(CInt(source.RetainedContent.Description.Width), CInt(source.RetainedContent.Description.Height))
        End If
        Dim texture = source.RetainedContent.QueryInterface(Of ID3D12Resource)()
        recordingFrame.Uploads.Add(texture)
        If imagePipeline Is Nothing Then imagePipeline = _deviceManager.GetImages(FloatTarget)
        imagePipeline.DrawTexture(_commandList, recordingFrame.Uploads, recordingFrame.Rtv, texture, dest, _size, 1.0F, clip, scale:=SampleScale,
                                  encode:=Not FloatTarget AndAlso texture.Description.Format = Format.R16G16B16A16_Float,
                                  descriptorArena:=recordingFrame.DescriptorArena, cubicSampling:=True)
        If source.ViewOverlay.Ink.A > 0 Then
            source.ViewOverlay.Draw(_deviceManager.GetShapes(FloatTarget), _commandList, recordingFrame.Rtv, _size, panelBounds, clip, SampleScale)
        End If
    End Sub

    Friend Sub DrawPremultipliedImage(width As Integer, height As Integer, bgra As Byte(), dest As RectangleF, opacity As Single,
                                     Optional maskBounds As RectangleF = Nothing, Optional radius As Single = 0, Optional corners As Integer = 0,
                                     Optional glyphInk As Color4? = Nothing, Optional subpixel As Boolean = False,
                                     Optional textTile As Boolean = False, Optional sourceUV As RectangleF? = Nothing,
                                     Optional cubicSampling As Boolean = False)
        FlushSolidRectangles()
        If recordingFrame Is Nothing Then Throw New InvalidOperationException("Drawing requires an open frame.")
        Dim bytesPerPixel = If(glyphInk.HasValue AndAlso Not subpixel, 1, 4)
        Dim requiredBytes = CLng(width) * height * bytesPerPixel
        If width <= 0 OrElse height <= 0 OrElse bgra Is Nothing OrElse bgra.LongLength < requiredBytes OrElse
           (Not glyphInk.HasValue AndAlso Not textTile AndAlso bgra.LongLength <> requiredBytes) Then
            Throw New ArgumentException("Expected a tightly packed premultiplied BGRA8 source.", NameOf(bgra))
        End If
        If dest.Width <= 0 OrElse dest.Height <= 0 OrElse opacity <= 0 Then Return
        If imagePipeline Is Nothing Then imagePipeline = _deviceManager.GetImages(FloatTarget)
        Dim solid As Color4
        If Not glyphInk.HasValue AndAlso Not textTile AndAlso TryGetSolidBgra(bgra, solid) Then
            If solid.A <> 0 OrElse solid.R <> 0 OrElse solid.G <> 0 OrElse solid.B <> 0 Then
                imagePipeline.DrawSolid(_commandList, recordingFrame.Rtv, solid, dest, _size, Math.Clamp(opacity, 0.0F, 1.0F), FrameClip,
                                        maskBounds, radius, corners, SampleScale)
            End If
            Return
        End If
        If (glyphInk.HasValue OrElse textTile) AndAlso collectingGlyphs IsNot Nothing AndAlso width <= D3D12_GlyphPage.MaxWidth AndAlso height <= D3D12_GlyphPage.MaxHeight Then
            Dim pageFormat = If(bytesPerPixel = 1, Format.R8_UNorm, Format.B8G8R8A8_UNorm)
            Dim glyphPageWidth = If(subpixel, D3D12_GlyphPage.SubpixelWidth, D3D12_GlyphPage.GrayWidth)
            ' Long text runs still use the same coverage pixels, without a texture and SRV heap per run.
            While glyphPageWidth < width
                glyphPageWidth *= 2
            End While
            Dim uv As RectangleF
            Dim page As D3D12_GlyphPage = Nothing
            Dim packed As Boolean
            Dim hasPage As Boolean
            For i = glyphPages.Count - 1 To 0 Step -1
                Dim candidate = glyphPages(i)
                If candidate.Format <> pageFormat OrElse candidate.Width <> glyphPageWidth Then Continue For
                hasPage = True
                If Not candidate.Pack(_deviceManager.Device, _commandList, width, height, bgra, recordingFrame.UploadArena, recordingFrame.Uploads, uv) Then Continue For
                page = candidate
                packed = True
                Exit For
            Next
            If Not packed Then
                Dim pageHeight = If(Not hasPage AndAlso height <= D3D12_GlyphPage.InitialHeight,
                                    D3D12_GlyphPage.InitialHeight, D3D12_GlyphPage.MaxHeight)
                page = New D3D12_GlyphPage(_deviceManager, pageFormat, glyphPageWidth, pageHeight)
                glyphPages.Add(page)
                glyphPageBytes += page.CacheBytes
                page.Activate(_commandList)
                packed = page.Pack(_deviceManager.Device, _commandList, width, height, bgra, recordingFrame.UploadArena, recordingFrame.Uploads, uv)
            End If
            If packed Then
                collectingGlyphs.Runs.Add((page.Heap, dest, uv, subpixel, textTile))
                imagePipeline.DrawDescriptor(_commandList, recordingFrame.Rtv, page.Heap, dest, _size, 1, FrameClip, uv:=uv, scale:=SampleScale, glyphInk:=glyphInk, subpixel:=subpixel)
                Return
            End If
        End If
        imagePipeline.Draw(_commandList, recordingFrame.Uploads, recordingFrame.Rtv, width, height, bgra, dest, _size, Math.Clamp(opacity, 0.0F, 1.0F), FrameClip, collectingGlyphs, maskBounds, radius, corners, scale:=SampleScale,
                           uploadFormat:=If(bytesPerPixel = 1, Format.R8_UNorm, Format.B8G8R8A8_UNorm), sourceUV:=If(sourceUV.HasValue, sourceUV.Value, Nothing),
                           glyphInk:=glyphInk, subpixel:=subpixel, uploadArena:=recordingFrame.UploadArena, descriptorArena:=recordingFrame.DescriptorArena,
                           imageStorage:=Not glyphInk.HasValue AndAlso Not textTile, cubicSampling:=cubicSampling)
    End Sub

    Private Shared Function TryGetSolidBgra(pixels As Byte(), ByRef color As Color4, Optional length As Integer = 0) As Boolean
        Dim texels = System.Runtime.InteropServices.MemoryMarshal.Cast(Of Byte, UInteger)(pixels.AsSpan(0, If(length = 0, pixels.Length, length)))
        Dim first = texels(0)
        For i = 1 To texels.Length - 1
            If texels(i) <> first Then Return False
        Next
        color = New Color4(pixels(2) / 255.0F, pixels(1) / 255.0F, pixels(0) / 255.0F, pixels(3) / 255.0F)
        Return True
    End Function

    Friend Sub DrawGlyphCoverage(width As Integer, height As Integer, pixels As Byte(), bounds As RectangleF, ink As Color4, Optional subpixel As Boolean = False)
        DrawPremultipliedImage(width, height, pixels, bounds, 1, glyphInk:=ink, subpixel:=subpixel)
    End Sub

    Friend Function DrawLinearTile(width As Integer, height As Integer, getPixels As Func(Of Byte()), dest As RectangleF,
                              uv As RectangleF, nearest As Boolean, key As Object, Optional sourceFormat As Format = Format.R16G16B16A16_Float,
                              Optional cubicSampling As Boolean = False, Optional imageStorage As Boolean = True,
                              Optional maskBounds As RectangleF = Nothing, Optional radius As Single = 0, Optional corners As Integer = 0, Optional streaming As Boolean = False) As Boolean
        FlushSolidRectangles()
        If recordingFrame Is Nothing Then Throw New InvalidOperationException("Drawing requires an open frame.")
        If dest.Width <= 0 OrElse dest.Height <= 0 OrElse Not dest.IntersectsWith(FrameClip) Then Return False
        If imagePipeline Is Nothing Then imagePipeline = _deviceManager.GetImages(FloatTarget)
        Dim cacheKey As Object = Nothing
        If key IsNot Nothing Then
            cacheKey = (If(sourceFormat = Format.R16G16B16A16_Float, D3D12_TextureCache.TextureKind.Tile, D3D12_TextureCache.TextureKind.Image),
                        key, width, height, sourceFormat)
        End If
        Dim immutableKey = If(imageStorage AndAlso sourceFormat = Format.B8G8R8A8_UNorm AndAlso TypeOf key Is ValueTuple(Of Object, Integer),
                              DirectCast(key, ValueTuple(Of Object, Integer)), Nothing)
        If immutableKey.Item1 IsNot Nothing AndAlso lastSolidImage.Equals(immutableKey) Then
            DrawConstantImage(lastSolidColor, dest, maskBounds, radius, corners)
            Return True
        End If
        Dim texture = AcquireTexture(cacheKey)
        If texture Is Nothing Then
            Dim expectedBytes = CLng(width) * height * If(sourceFormat = Format.R16G16B16A16_Float, 8, 4)
            Dim pixels = getPixels()
            If width <= 0 OrElse height <= 0 OrElse pixels Is Nothing OrElse pixels.LongLength <> expectedBytes Then Throw New ArgumentException("Unexpected cached texture size.")
            Dim solid As Color4
            If sourceFormat = Format.B8G8R8A8_UNorm AndAlso TryGetSolidBgra(pixels, solid) Then
                If immutableKey.Item1 IsNot Nothing Then
                    lastSolidImage = immutableKey
                    lastSolidColor = solid
                End If
                DrawConstantImage(solid, dest, maskBounds, radius, corners)
                Return True
            End If
            texture = imagePipeline.UploadTexture(_commandList, recordingFrame.Uploads, recordingFrame.Uploads, width, height, pixels, sourceFormat,
                                                  recordingFrame.UploadArena, packGray:=imageStorage AndAlso cacheKey IsNot Nothing, imageStorage:=imageStorage, streaming:=streaming)
            If cacheKey IsNot Nothing Then stagedTextures.Add(cacheKey, (texture, Nothing))
        End If
        imagePipeline.DrawTexture(_commandList, recordingFrame.Uploads, recordingFrame.Rtv, texture, dest, _size, 1, FrameClip,
                                  maskBounds:=maskBounds, radius:=radius, corners:=corners,
                                  scale:=SampleScale, encode:=Not FloatTarget AndAlso sourceFormat = Format.R16G16B16A16_Float,
                                  uv:=uv, pointSample:=nearest, descriptorArena:=recordingFrame.DescriptorArena, cubicSampling:=cubicSampling)
        Return True
    End Function

    Private Sub DrawConstantImage(color As Color4, dest As RectangleF, mask As RectangleF, radius As Single, corners As Integer)
        If color.A > 0 Then imagePipeline.DrawSolid(_commandList, recordingFrame.Rtv, color, dest, _size, 1, FrameClip,
                                                   mask, radius, corners, SampleScale)
    End Sub

    Private Function AcquireTexture(key As Object) As ID3D12Resource
        If key Is Nothing Then Return Nothing
        Dim texture As ID3D12Resource = Nothing
        Dim staged As (Texture As ID3D12Resource, Family As Object) = (Nothing, Nothing)
        If stagedTextures.TryGetValue(key, staged) Then Return staged.Texture
        texture = _deviceManager.Textures.Acquire(key)
        If texture IsNot Nothing Then recordingFrame.Uploads.Add(texture)
        Return texture
    End Function

    Private Shared Function MakeNoise() As Byte()
        Dim pixels(D3D_NoiseTexture.Edge * D3D_NoiseTexture.Edge * 4 - 1) As Byte
        Dim random As New Random(1059)
        For i = 0 To pixels.Length - 1 Step 4
            Dim gray = CByte(random.Next(256))
            pixels(i) = gray
            pixels(i + 1) = gray
            pixels(i + 2) = gray
            pixels(i + 3) = 255
        Next
        Return pixels
    End Function

    Friend Sub DrawNoise(bounds As RectangleF, scale As Single, opacity As Byte)
        If opacity = 0 OrElse Not bounds.IntersectsWith(FrameClip) Then Return
        FlushSolidRectangles()
        If imagePipeline Is Nothing Then imagePipeline = _deviceManager.GetImages(FloatTarget)
        Const edge = D3D_NoiseTexture.Edge
        Dim texture = AcquireTexture(D3D12_TextureCache.TextureKind.Noise)
        If texture Is Nothing Then
            texture = imagePipeline.UploadTexture(_commandList, recordingFrame.Uploads, recordingFrame.Uploads,
                edge, edge, MakeNoise(), Format.B8G8R8A8_UNorm, recordingFrame.UploadArena)
            stagedTextures.Add(D3D12_TextureCache.TextureKind.Noise, (texture, Nothing))
        End If
        Dim stepSize = 1.0F / Math.Max(1.0F, edge * scale)
        imagePipeline.DrawTexture(_commandList, recordingFrame.Uploads, recordingFrame.Rtv, texture,
                                  bounds, _size, opacity / 255.0F, FrameClip, sigma:=-1, stepX:=stepSize, stepY:=stepSize,
                                  scale:=SampleScale, descriptorArena:=recordingFrame.DescriptorArena)
    End Sub

    Friend Sub DrawBlurredBackdrop(image As Image, dest As RectangleF, radius As Integer, passes As Integer, downsample As Integer,
                                    Optional sourceVersion As Integer = 0, Optional sourceIdentity As Object = Nothing)
        FlushSolidRectangles()
        If recordingFrame Is Nothing Then Throw New InvalidOperationException("Drawing requires an open frame.")
        If dest.Width <= 0 OrElse dest.Height <= 0 OrElse image Is Nothing OrElse Not dest.IntersectsWith(FrameClip) Then Return
        Dim down = If(radius > 0 AndAlso passes > 0, Math.Max(1, downsample), 1)
        Dim size As New Size(Math.Max(1, CInt(Math.Ceiling(dest.Width / down))), Math.Max(1, CInt(Math.Ceiling(dest.Height / down))))
        Dim target As New Rectangle(0, 0, size.Width, size.Height)
        Dim factor = Math.Max(size.Width / CSng(image.Width), size.Height / CSng(image.Height))
        Dim scaled As New SizeF(image.Width * factor, image.Height * factor)
        Dim cover As New RectangleF((size.Width - scaled.Width) / 2, (size.Height - scaled.Height) / 2, scaled.Width, scaled.Height)
        If imagePipeline Is Nothing Then imagePipeline = _deviceManager.GetImages(FloatTarget)
        Dim imageKey = D3D12_PaintContext.ImageCacheKey(image)
        If sourceIdentity Is Nothing AndAlso sourceVersion = 0 AndAlso lastSolidImage.Equals(imageKey) Then
            DrawConstantImage(lastSolidColor, dest, Nothing, 0, 0)
            Return
        End If
        Dim sourceKey As Object = (imageKey, sourceVersion, sourceIdentity)
        Dim sourceFamily = If(sourceIdentity, imageKey.Identity)
        If radius <= 0 OrElse passes <= 0 Then
            ' Sample the cover crop directly instead of resampling a window-sized intermediate.
            Dim uv As New RectangleF(-cover.X / cover.Width, -cover.Y / cover.Height, size.Width / cover.Width, size.Height / cover.Height)
            Dim texture = GetBackdropSource(image, sourceKey, sourceFamily, recordingFrame, dest, sourceIdentity Is Nothing AndAlso sourceVersion = 0, uv)
            If texture Is Nothing Then Return
            imagePipeline.DrawTexture(_commandList, recordingFrame.Uploads, recordingFrame.Rtv, texture, dest, _size, 1, FrameClip,
                                      scale:=SampleScale, uv:=uv, descriptorArena:=recordingFrame.DescriptorArena, cubicSampling:=True)
            Return
        End If
        Dim key = (D3D12_TextureCache.TextureKind.Backdrop, sourceKey, size, radius, passes, down)
        Dim frame = recordingFrame
        Dim output = AcquireTexture(key)
        If output Is Nothing Then
            Dim source = GetBackdropSource(image, sourceKey, sourceFamily, frame, dest, sourceIdentity Is Nothing AndAlso sourceVersion = 0)
            If source Is Nothing Then Return
            Dim rtv As CpuDescriptorHandle
            output = CreateEffectTarget(size, rtv)
            _deviceManager.GetImages().DrawTexture(_commandList, frame.Uploads, rtv, source, cover, size, 1, target, descriptorArena:=frame.DescriptorArena, cubicSampling:=True)
            _commandList.ResourceBarrierTransition(output, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource)
            ' The horizontal pass consumes the cover. Reuse the cover for the final pass;
            ' clear it first because the image pipeline uses premultiplied alpha blending.
            Dim sigma = CSng(Math.Sqrt(passes / 3.0R) * radius / down)
            Dim scratchView As CpuDescriptorHandle
            Dim scratch = CreateEffectTarget(size, scratchView)
            _deviceManager.GetImages().DrawTexture(_commandList, frame.Uploads, scratchView, output, target, size, 1, target,
                sigma:=sigma, stepX:=1.0F / size.Width, descriptorArena:=frame.DescriptorArena)
            _commandList.ResourceBarrierTransition(scratch, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource)
            _commandList.ResourceBarrierTransition(output, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget)
            _commandList.ClearRenderTargetView(rtv, New Color4(0, 0, 0, 0))
            _deviceManager.GetImages().DrawTexture(_commandList, frame.Uploads, rtv, scratch, target, size, 1, target,
                sigma:=sigma, stepY:=1.0F / size.Height, descriptorArena:=frame.DescriptorArena)
            _commandList.ResourceBarrierTransition(output, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource)
            ' Keep the latest result produced by this presenter. Other presenters can reuse
            ' this result by exact key, and GPU work has its own reference to the prior size.
            stagedTextures.Add(key, (output, backdropOutputFamily))
        End If
        imagePipeline.DrawTexture(_commandList, frame.Uploads, frame.Rtv, output, dest, _size, 1, FrameClip, scale:=SampleScale, descriptorArena:=frame.DescriptorArena, cubicSampling:=True)
    End Sub

    ' Nothing means the solid fallback has already painted the destination.
    Private Function GetBackdropSource(image As Image, key As Object, family As Object, frame As BackBufferFrame,
                                       dest As RectangleF, immutable As Boolean, Optional ByRef uv As RectangleF = Nothing) As ID3D12Resource
        Dim cacheKey As Object = (D3D12_TextureCache.TextureKind.BackdropSource, key)
        Dim source = AcquireTexture(cacheKey)
        If source Is Nothing Then
            Dim region = New Rectangle(Point.Empty, image.Size)
            If Not uv.IsEmpty AndAlso FrameClip <> _owner.ClientRectangle AndAlso TypeOf image Is Bitmap AndAlso Not GlobalOptions.HDR.Enabled Then
                Dim crop = BackdropCrop(image.Size, dest, FrameClip, uv)
                If Not crop.IsEmpty Then
                    region = crop
                    cacheKey = (D3D12_TextureCache.TextureKind.BackdropSource, key, region)
                    source = AcquireTexture(cacheKey)
                    If source IsNot Nothing Then Return source
                End If
            End If
            ' UploadTexture copies into fence-owned upload memory synchronously. Reuse the
            ' CPU staging buffer instead of allocating a full wallpaper on the LOH per miss.
            Dim pixels = System.Buffers.ArrayPool(Of Byte).Shared.Rent(region.Width * region.Height * 4)
            Try
                If region.Size = image.Size Then
                    D3D_BitmapStorage.DecodeImage(image, pixels)
                Else
                    D3D_BitmapStorage.DecodeRegion(image, region, pixels)
                End If
                ' A constant stays constant under cover sampling and both blur passes.
                ' The rented array may contain unrelated bytes beyond the decoded region.
                Dim solid As Color4
                If TryGetSolidBgra(pixels, solid, region.Width * region.Height * 4) Then
                    If immutable AndAlso region.Size = image.Size Then
                        lastSolidImage = D3D12_PaintContext.ImageCacheKey(image)
                        lastSolidColor = solid
                    End If
                    DrawConstantImage(solid, dest, Nothing, 0, 0)
                    Return Nothing
                End If
                source = _deviceManager.GetImages().UploadTexture(_commandList, frame.Uploads, frame.Uploads, region.Width, region.Height,
                    pixels, Format.B8G8R8A8_UNorm, frame.UploadArena, packGray:=True, imageStorage:=True)
            Finally
                System.Buffers.ArrayPool(Of Byte).Shared.Return(pixels)
            End Try
            ' A caption strip must not evict the full wallpaper used by other presenters.
            Dim cacheFamily As Object = If(region.Size = image.Size, CObj((D3D12_TextureCache.TextureKind.BackdropSource, family)), backdropCropFamily)
            stagedTextures.Add(cacheKey, (source, cacheFamily))
        End If
        Return source
    End Function

    Friend Shared Function BackdropCrop(size As Drawing.Size, dest As RectangleF, clip As Rectangle, ByRef uv As RectangleF) As Rectangle
        Dim visible = RectangleF.Intersect(dest, clip)
        If visible.Width <= 0 OrElse visible.Height <= 0 Then Return Rectangle.Empty
        Dim dx = uv.Width * size.Width / dest.Width, dy = uv.Height * size.Height / dest.Height
        ' Image.hlsl switches to fractional tap spacing above 2 texels per output pixel.
        ' Keep the original sampling grid in that case. Otherwise four taps plus a guard suffice.
        If dx > 2 OrElse dy > 2 Then Return Rectangle.Empty
        Dim x = uv.X * size.Width, y = uv.Y * size.Height
        Dim crop = Rectangle.FromLTRB(Math.Max(0, CInt(Math.Floor(x + (visible.Left - dest.Left) * dx)) - 5),
                                      Math.Max(0, CInt(Math.Floor(y + (visible.Top - dest.Top) * dy)) - 5),
                                      Math.Min(size.Width, CInt(Math.Ceiling(x + (visible.Right - dest.Left) * dx)) + 5),
                                      Math.Min(size.Height, CInt(Math.Ceiling(y + (visible.Bottom - dest.Top) * dy)) + 5))
        If crop.Width <= 0 OrElse crop.Height <= 0 OrElse CLng(crop.Width) * crop.Height * 2 >= CLng(size.Width) * size.Height Then Return Rectangle.Empty
        uv = New RectangleF((x - crop.X) / crop.Width, (y - crop.Y) / crop.Height,
                            uv.Width * size.Width / crop.Width, uv.Height * size.Height / crop.Height)
        Return crop
    End Function

    Private Function CreateEffectTarget(size As Size, ByRef rtv As CpuDescriptorHandle) As ID3D12Resource
        Dim device = _deviceManager.Device
        Dim desc = ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, CUInt(size.Width), CUInt(size.Height), 1, 1, flags:=ResourceFlags.AllowRenderTarget)
        Dim resource = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.RenderTarget)
        recordingFrame.Uploads.Add(resource)
        Dim heap = device.CreateDescriptorHeap(New DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 1))
        recordingFrame.Uploads.Add(heap)
        rtv = heap.GetCPUDescriptorHandleForHeapStart()
        device.CreateRenderTargetView(resource, Nothing, rtv)
        _commandList.ClearRenderTargetView(rtv, New Color4(0, 0, 0, 0))
        Return resource
    End Function

    Friend Sub DrawGlyphBatch(key As Object, ink As Color4, createRuns As Action, Optional placement As PointF = Nothing)
        Dim scaledKey As Object = (key, SampleScale)
        If Not TryDrawCachedGlyphBatch(scaledKey, ink, placement) Then RecordGlyphBatch(scaledKey, placement, createRuns)
    End Sub

    Friend Function TryDrawCachedGlyphBatch(key As Object, ink As Color4, placement As PointF) As Boolean
        FlushSolidRectangles()
        Dim batch As D3D12_ImagePipeline.GlyphBatch = Nothing
        lastGlyphUse = D3D_GpuCache.NextTick()
        If Not glyphs.TryGetValue(key, batch) Then Return False
        If imagePipeline Is Nothing Then imagePipeline = _deviceManager.GetImages(FloatTarget)
        For Each run In batch.Runs
            Dim dest = run.Dest
            dest.Offset(placement.X - batch.Placement.X, placement.Y - batch.Placement.Y)
            imagePipeline.DrawDescriptor(_commandList, recordingFrame.Rtv, run.Heap, dest, _size, 1.0F, FrameClip, uv:=run.UV, scale:=SampleScale,
                                         glyphInk:=If(run.ColorTile, CType(Nothing, Color4?), ink), subpixel:=run.Subpixel)
        Next
        Return True
    End Function

    Friend Sub RecordGlyphBatch(key As Object, placement As PointF, createRuns As Action)
        If GlobalOptions.GpuCacheBudgetBytes = 0 Then
            createRuns()
            Return
        End If
        Dim batch As New D3D12_ImagePipeline.GlyphBatch() With {.Placement = placement}
        collectingGlyphs = batch
        Try
            createRuns()
            glyphs.Add(key, batch)
            unpublishedGlyphs.Add(key)
            ' Count metadata even for empty runs so the global budget bounds every key.
            batch.EstimatedBytes += 64L + 48L * batch.Runs.Count
            glyphBytes += batch.EstimatedBytes
        Catch
            ' Keep any partially recorded resources alive if the caller handles the error.
            recordingFrame.Uploads.Add(batch)
            Throw
        Finally
            collectingGlyphs = Nothing
        End Try
    End Sub

    Friend Sub RenderRectangle(bounds As Rectangle, color As Color4)
        If recordingFrame Is Nothing Then
            RenderGeometry(bounds, color, color, bounds.Top, Math.Max(1, bounds.Height), 0, 0, False)
            Return
        End If
        Dim region = Rectangle.Intersect(bounds, FrameClip)
        If region.Width <= 0 OrElse region.Height <= 0 Then Return
        If solidConstants Is Nothing Then solidConstants = New Single(59) {}
        Dim offset = 4 + solidCount * 8
        solidConstants(offset) = region.Left
        solidConstants(offset + 1) = region.Top
        solidConstants(offset + 2) = region.Right
        solidConstants(offset + 3) = region.Bottom
        solidConstants(offset + 4) = color.R
        solidConstants(offset + 5) = color.G
        solidConstants(offset + 6) = color.B
        solidConstants(offset + 7) = color.A
        solidCount += 1
        If solidCount = D3D12_RectanglePipeline.SolidBatchLimit Then FlushSolidRectangles()
    End Sub

    Private Sub FlushSolidRectangles()
        If solidCount = 0 Then Return
        If _rectanglePipeline Is Nothing Then _rectanglePipeline = _deviceManager.GetShapes(FloatTarget)
        _rectanglePipeline.RecordSolidBatch(_commandList, recordingFrame.Rtv, _size, SampleScale, solidConstants, solidCount)
        solidCount = 0
    End Sub

    Friend Sub RenderLinearGradient(bounds As Rectangle, startColor As Color4, endColor As Color4)
        RenderGeometry(bounds, startColor, endColor, bounds.Top, Math.Max(1, bounds.Height), 0, 0, False)
    End Sub

    Friend Sub RenderRoundedRectangle(bounds As RectangleF, radius As Single, color As Color4, Optional stroke As Single = 0)
        Dim effectiveRadius = Math.Clamp(radius, 0.0F, Math.Max(0.0F, Math.Min(bounds.Width, bounds.Height) / 2.0F))
        RenderContour(bounds, color, effectiveRadius, stroke, D3D12_GeometryKind.RoundedRectangle)
    End Sub

    Friend Sub RenderEllipse(bounds As RectangleF, color As Color4, stroke As Single)
        RenderContour(bounds, color, 0, stroke, D3D12_GeometryKind.Ellipse)
    End Sub

    Private Sub RenderContour(bounds As RectangleF, color As Color4, radius As Single, stroke As Single, kind As D3D12_GeometryKind)
        If bounds.Width <= 0 OrElse bounds.Height <= 0 OrElse Not Single.IsFinite(stroke) Then Return
        ' Keep the centreline exact. Only the drawing bounds include the outer stroke and AA fringe.
        RenderGeometry(bounds, color, color, 0, 1, radius, stroke, stroke > 0,
                       kind:=kind, coveragePadding:=stroke / 2.0F + 1.0F / SampleScale)
    End Sub

    Friend Sub RenderLine(start As Vector2, finish As Vector2, width As Single, color As Color4, roundCaps As Boolean)
        Dim delta = finish - start
        Dim length = delta.Length()
        If Not Single.IsFinite(length) OrElse Not Single.IsFinite(width) OrElse width <= 0 Then Return
        Dim half = width / 2.0F
        If length = 0 Then
            If roundCaps Then RenderEllipse(New RectangleF(start.X - half, start.Y - half, width, width), color, 0)
            Return
        End If

        ' Limit shading to a quad around the segment, including the samples at its edges.
        Dim fringe = 1.0F / SampleScale
        Dim axis = delta / length
        Dim side = New Vector2(-axis.Y, axis.X) * (half + fringe)
        Dim cap = axis * (If(roundCaps, half, 0.0F) + fringe)
        Dim a = start - cap + side
        Dim b = finish + cap + side
        Dim c = finish + cap - side
        Dim d = start - cap - side
        Dim p0 As New PointF(a.X, a.Y)
        Dim p1 As New PointF(b.X, b.Y)
        Dim p2 As New PointF(c.X, c.Y)
        Dim p3 As New PointF(d.X, d.Y)
        Dim bounds = RectangleF.FromLTRB(Math.Min(start.X, finish.X), Math.Min(start.Y, finish.Y),
                                         Math.Max(start.X, finish.X), Math.Max(start.Y, finish.Y))
        RenderGeometry(bounds, color, color, 0, 1, 0, width, False,
                       triangleVertices:={p0, p1, p2, p0, p2, p3},
                       kind:=If(roundCaps, D3D12_GeometryKind.RoundLine, D3D12_GeometryKind.FlatLine),
                       linePoints:=New Vector4(start.X, start.Y, finish.X, finish.Y), coveragePadding:=half + fringe)
    End Sub

    Friend Sub RenderJoinedRoundLines(start As Vector2, joint As Vector2, finish As Vector2, width As Single, color As Color4)
        If Not Single.IsFinite(width) OrElse width <= 0 Then Return
        Dim low = Vector2.Min(Vector2.Min(start, joint), finish)
        Dim high = Vector2.Max(Vector2.Max(start, joint), finish)
        Dim bounds = RectangleF.FromLTRB(low.X, low.Y, high.X, high.Y)
        RenderGeometry(bounds, color, color, 0, 1, 0, width, False,
                       kind:=D3D12_GeometryKind.JoinedRoundLines,
                       linePoints:=New Vector4(start.X, start.Y, finish.X, finish.Y), lineJoin:=joint,
                       coveragePadding:=width / 2.0F + 1.0F / SampleScale)
    End Sub

    Friend Sub RenderRectangleStroke(bounds As Rectangle, strokeWidth As Single, color As Color4)
        If strokeWidth <= 0 OrElse bounds.Width <= 0 OrElse bounds.Height <= 0 Then Return
        Dim effectiveStroke = Math.Min(strokeWidth, Math.Min(bounds.Width, bounds.Height) / 2.0F)
        RenderGeometry(bounds, color, color, bounds.Top, Math.Max(1, bounds.Height), 0,
            effectiveStroke, True)
    End Sub

    Friend Sub DrawShape(bounds As Rectangle, radius As Single, first As Color4, last As Color4, gradient As RectangleF,
                         horizontal As Boolean, maskRadius As Single, maskBox As RectangleF)
        If bounds.Width < 1 OrElse bounds.Height < 1 Then Return
        Dim extent = If(horizontal, gradient.Width, gradient.Height)
        RenderGeometry(bounds, first, last, If(horizontal, gradient.Left, gradient.Top), Math.Max(extent, 1),
                       Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2.0F), 0, False,
                       horizontal:=horizontal, maskRadius:=maskRadius, maskBox:=maskBox)
    End Sub

    Friend Sub DrawArc(area As RectangleF, width As Single, start As Single, sweep As Single, first As Color4, last As Color4, fraction As Single)
        If sweep <= 0 OrElse width <= 0 OrElse area.Width <= 0 OrElse area.Height <= 0 Then Return
        Dim radius = Math.Min(area.Width, area.Height) / 2.0F
        area.Inflate(width / 2 + 1, width / 2 + 1)
        Dim arc As New System.Numerics.Vector4(CSng(start * Math.PI / 180), CSng(Math.Min(sweep, 360) * Math.PI / 180), radius, fraction)
        RenderGeometry(Rectangle.Round(area), first, last, 0, 1, 0, width, False, arc:=arc)
    End Sub

    Friend Sub RenderPanelShape(bounds As Rectangle, color As Color4, radius As Single, stroke As Single, mask As Integer)
        radius = Math.Clamp(radius, 0, Math.Max(0, Math.Min(bounds.Width, bounds.Height) / 2.0F))
        RenderGeometry(bounds, color, color, 0, 1, radius, stroke, stroke > 0, cornerMask:=mask)
    End Sub

    Private Sub RenderGeometry(bounds As RectangleF,
                                       startColor As Color4,
                                       endColor As Color4,
                                       gradientTop As Single,
                                       gradientHeight As Single,
                                       cornerRadius As Single,
                                       strokeWidth As Single,
                                       strokeMode As Boolean,
                                       Optional triangleVertices As PointF() = Nothing,
                                       Optional triangleCoverage As Single() = Nothing,
                                       Optional cornerMask As Integer = 15, Optional horizontal As Boolean = False,
                                       Optional maskRadius As Single = 0, Optional maskBox As RectangleF = Nothing,
                                       Optional arc As Vector4 = Nothing,
                                        Optional kind As D3D12_GeometryKind = D3D12_GeometryKind.Legacy,
                                        Optional linePoints As Vector4 = Nothing, Optional lineJoin As Vector2 = Nothing,
                                        Optional coveragePadding As Single = 0)
        FlushSolidRectangles()
        If _disposed Then Throw New ObjectDisposedException(NameOf(D3D12_CompositionPresenter))
        If _owner.IsDisposed OrElse Not _owner.IsHandleCreated OrElse _owner.Handle <> _handle Then
            Throw New InvalidOperationException("The target HWND changed during presenter lifetime.")
        End If
        Dim drawBounds = bounds
        drawBounds.Inflate(coveragePadding, coveragePadding)
        Dim clip As New Rectangle(0, 0, _size.Width, _size.Height)
        If recordingFrame Is Nothing Then Throw New InvalidOperationException("Geometry requires an active DX12 frame.")
        clip.Intersect(FrameClip)
        Dim intersection = RectangleF.Intersect(clip, drawBounds)
        If intersection.Width <= 0 OrElse intersection.Height <= 0 Then Return
        Dim clipped = Rectangle.FromLTRB(CInt(Math.Floor(intersection.Left)), CInt(Math.Floor(intersection.Top)),
                                         CInt(Math.Ceiling(intersection.Right)), CInt(Math.Ceiling(intersection.Bottom)))

        If _rectanglePipeline Is Nothing Then _rectanglePipeline = _deviceManager.GetShapes(FloatTarget)
        Dim vertexCount As Integer
        Dim upload = If(triangleVertices Is Nothing,
            _rectanglePipeline.RectangleVertices(vertexCount),
            _rectanglePipeline.UploadTriangles(_size, triangleVertices, vertexCount, triangleCoverage, recordingFrame.UploadArena, recordingFrame.Uploads))
        _rectanglePipeline.RecordDraw(_commandList, upload, vertexCount, _size, clipped, bounds, recordingFrame.Rtv,
            startColor, endColor, gradientTop, gradientHeight, cornerRadius, strokeWidth, strokeMode, cornerMask,
            horizontal, maskRadius, maskBox, arc, SampleScale, kind, linePoints, lineJoin)
    End Sub

    Friend Sub DrawTriangles(points As PointF(), color As Color4)
        If points.Length < 3 Then Return
        Dim bounds = PolygonBounds(points)
        If bounds.Width > 0 AndAlso bounds.Height > 0 Then RenderGeometry(bounds, color, color, 0, 1, 0, 0, False, points)
    End Sub

    Friend Sub RenderPolygon(points As PointF(), color As Color4)
        Dim triangles = TriangulateSimplePolygon(points)
        Dim vertices As New List(Of PointF)(triangles)
        Dim coverage As New List(Of Single)(Enumerable.Repeat(1.0F, triangles.Length))
        AppendAntialiasFringe(points, vertices, coverage, 1.0F)
        Dim bounds = PolygonBounds(points)
        bounds.Inflate(1, 1)
        RenderGeometry(bounds, color, color, bounds.Top, Math.Max(1, bounds.Height), 0, 0, False,
            vertices.ToArray(), coverage.ToArray())
    End Sub

    Private Shared Sub AppendAntialiasFringe(contour As PointF(), vertices As List(Of PointF), coverage As List(Of Single), width As Single)
        Dim outwardSign = If(PolygonSignedArea(contour) > 0, 1.0R, -1.0R)
        For i = 0 To contour.Length - 1
            Dim a = contour(i)
            Dim b = contour((i + 1) Mod contour.Length)
            Dim dx = CDbl(b.X) - a.X
            Dim dy = CDbl(b.Y) - a.Y
            Dim length = Math.Sqrt(dx * dx + dy * dy)
            If length < 0.00000001R Then Continue For
            Dim nx = CSng(outwardSign * dy / length * width)
            Dim ny = CSng(outwardSign * -dx / length * width)
            Dim outerA As New PointF(a.X + nx, a.Y + ny)
            Dim outerB As New PointF(b.X + nx, b.Y + ny)
            vertices.AddRange({a, b, outerB, a, outerB, outerA})
            coverage.AddRange({1.0F, 1.0F, 0.0F, 1.0F, 0.0F, 0.0F})
        Next
    End Sub

    Friend Sub RenderTransformedPolygon(points As PointF(), transform As System.Numerics.Matrix3x2, color As Color4)
        ValidatePolygonTransform(transform)
        If points Is Nothing Then Throw New ArgumentNullException(NameOf(points))
        If points.Length < 3 Then Throw New ArgumentException("At least three polygon points are required.", NameOf(points))
        Dim transformed(points.Length - 1) As PointF
        For i = 0 To points.Length - 1
            transformed(i) = TransformPoint(points(i), transform)
        Next
        RenderPolygon(transformed, color)
    End Sub

    Friend Sub RenderCubicBezierPath(startPoint As PointF,
                                     cubicSegments As PointF(),
                                     transform As System.Numerics.Matrix3x2,
                                     color As Color4,
                                     Optional flatnessTolerance As Single = 0.35F)
        If cubicSegments Is Nothing OrElse cubicSegments.Length < 3 OrElse cubicSegments.Length Mod 3 <> 0 Then
            Throw New ArgumentException("Closed cubic paths require control-point triples (control1, control2, endpoint).", NameOf(cubicSegments))
        End If
        If Not Single.IsFinite(flatnessTolerance) OrElse flatnessTolerance <= 0 Then
            Throw New ArgumentOutOfRangeException(NameOf(flatnessTolerance))
        End If
        ValidatePolygonTransform(transform)
        Dim transformedStart = TransformPoint(startPoint, transform)
        Dim transformedControls(cubicSegments.Length - 1) As PointF
        For i = 0 To cubicSegments.Length - 1
            transformedControls(i) = TransformPoint(cubicSegments(i), transform)
        Next
        Dim lastPoint = transformedControls(transformedControls.Length - 1)
        If DistanceSquared(transformedStart, lastPoint) > 0.0001R Then
            Throw New ArgumentException("Cubic path must end at its starting point.", NameOf(cubicSegments))
        End If

        Dim flattened As New List(Of PointF) From {transformedStart}
        Dim current = transformedStart
        For i = 0 To transformedControls.Length - 1 Step 3
            FlattenCubic(current, transformedControls(i), transformedControls(i + 1), transformedControls(i + 2),
                flatnessTolerance, 0, flattened)
            current = transformedControls(i + 2)
        Next
        If flattened.Count > 1 AndAlso DistanceSquared(flattened(0), flattened(flattened.Count - 1)) < 0.00000001R Then
            flattened.RemoveAt(flattened.Count - 1)
        End If
        RenderPolygon(flattened.ToArray(), color)
    End Sub

    Private Shared Function TransformPoint(point As PointF, transform As System.Numerics.Matrix3x2) As PointF
        If Not Single.IsFinite(point.X) OrElse Not Single.IsFinite(point.Y) Then
            Throw New ArgumentException("Path coordinates must be finite.", NameOf(point))
        End If
        Dim result = New PointF(
            point.X * transform.M11 + point.Y * transform.M21 + transform.M31,
            point.X * transform.M12 + point.Y * transform.M22 + transform.M32)
        If Not Single.IsFinite(result.X) OrElse Not Single.IsFinite(result.Y) Then
            Throw New ArgumentException("Transformed path coordinates must be finite.", NameOf(transform))
        End If
        Return result
    End Function

    Private Shared Sub ValidatePolygonTransform(transform As System.Numerics.Matrix3x2)
        If Not Single.IsFinite(transform.M11) OrElse Not Single.IsFinite(transform.M12) OrElse
           Not Single.IsFinite(transform.M21) OrElse Not Single.IsFinite(transform.M22) OrElse
           Not Single.IsFinite(transform.M31) OrElse Not Single.IsFinite(transform.M32) Then
            Throw New ArgumentException("Polygon transform must contain finite values.", NameOf(transform))
        End If
        Dim determinant = CDbl(transform.M11) * transform.M22 - CDbl(transform.M12) * transform.M21
        If Math.Abs(determinant) < 0.00000001R Then Throw New ArgumentException("Polygon transform must be invertible.", NameOf(transform))
    End Sub

    Private Shared Sub FlattenCubic(p0 As PointF, p1 As PointF, p2 As PointF, p3 As PointF,
                                    tolerance As Single, depth As Integer, output As List(Of PointF))
        If depth >= 12 OrElse Math.Max(DistanceToLine(p1, p0, p3), DistanceToLine(p2, p0, p3)) <= tolerance Then
            output.Add(p3)
            Return
        End If
        Dim p01 = Midpoint(p0, p1)
        Dim p12 = Midpoint(p1, p2)
        Dim p23 = Midpoint(p2, p3)
        Dim p012 = Midpoint(p01, p12)
        Dim p123 = Midpoint(p12, p23)
        Dim p0123 = Midpoint(p012, p123)
        FlattenCubic(p0, p01, p012, p0123, tolerance, depth + 1, output)
        FlattenCubic(p0123, p123, p23, p3, tolerance, depth + 1, output)
    End Sub

    Private Shared Function Midpoint(a As PointF, b As PointF) As PointF
        Return New PointF((a.X + b.X) * 0.5F, (a.Y + b.Y) * 0.5F)
    End Function

    Private Shared Function DistanceToLine(point As PointF, start As PointF, finish As PointF) As Double
        Dim dx = CDbl(finish.X) - start.X
        Dim dy = CDbl(finish.Y) - start.Y
        Dim length = Math.Sqrt(dx * dx + dy * dy)
        If length < 0.00000001R Then Return Math.Sqrt(DistanceSquared(point, start))
        Return Math.Abs(dx * (CDbl(point.Y) - start.Y) - dy * (CDbl(point.X) - start.X)) / length
    End Function

    Private Shared Function TriangulateSimplePolygon(points As PointF()) As PointF()
        If points Is Nothing OrElse points.Length < 3 Then Throw New ArgumentException("At least three polygon points are required.", NameOf(points))
        For Each p In points
            If Not Single.IsFinite(p.X) OrElse Not Single.IsFinite(p.Y) Then
                Throw New ArgumentException("Polygon coordinates must be finite.", NameOf(points))
            End If
        Next
        Dim vertices As New List(Of PointF)(points)
        RemoveCollinearVertices(vertices)
        If vertices.Count < 3 Then Throw New ArgumentException("Polygon is degenerate.", NameOf(points))
        RejectSelfIntersections(vertices, points)
        Dim signedArea = PolygonSignedArea(vertices)
        If Math.Abs(signedArea) < 0.0001R Then Throw New ArgumentException("Polygon has zero area.", NameOf(points))
        Dim winding As Integer = Math.Sign(signedArea)
        Dim remaining As New List(Of Integer)(Enumerable.Range(0, vertices.Count))
        Dim triangles As New List(Of PointF)((vertices.Count - 2) * 3)
        Dim maxIterations = vertices.Count * vertices.Count
        Dim iterations As Integer

        While remaining.Count > 3 AndAlso iterations < maxIterations
            iterations += 1
            Dim clippedEar = False
            For i = 0 To remaining.Count - 1
                Dim previousIndex = remaining((i + remaining.Count - 1) Mod remaining.Count)
                Dim currentIndex = remaining(i)
                Dim nextIndex = remaining((i + 1) Mod remaining.Count)
                Dim a = vertices(previousIndex)
                Dim b = vertices(currentIndex)
                Dim c = vertices(nextIndex)
                If winding * Cross(a, b, c) <= 0 Then Continue For

                Dim containsVertex = False
                For Each candidate In remaining
                    If candidate = previousIndex OrElse candidate = currentIndex OrElse candidate = nextIndex Then Continue For
                    If IsPointInTriangle(vertices(candidate), a, b, c, winding) Then
                        containsVertex = True
                        Exit For
                    End If
                Next
                If containsVertex Then Continue For

                triangles.Add(a)
                triangles.Add(b)
                triangles.Add(c)
                remaining.RemoveAt(i)
                clippedEar = True
                Exit For
            Next
            If Not clippedEar Then Throw New ArgumentException("Polygon could not be triangulated without overlap.", NameOf(points))
        End While
        If remaining.Count <> 3 Then Throw New ArgumentException("Polygon triangulation did not converge.", NameOf(points))
        triangles.Add(vertices(remaining(0)))
        triangles.Add(vertices(remaining(1)))
        triangles.Add(vertices(remaining(2)))
        Return triangles.ToArray()
    End Function

    Private Shared Sub RemoveCollinearVertices(vertices As List(Of PointF))
        For i = 0 To vertices.Count - 1
            If DistanceSquared(vertices(i), vertices((i + 1) Mod vertices.Count)) < 0.00000001R Then
                Throw New ArgumentException("Zero-length polygon edges are not supported.", NameOf(vertices))
            End If
        Next
        Dim changed = True
        While changed AndAlso vertices.Count >= 3
            changed = False
            For i = 0 To vertices.Count - 1
                Dim previous = vertices((i + vertices.Count - 1) Mod vertices.Count)
                Dim current = vertices(i)
                Dim nextPoint = vertices((i + 1) Mod vertices.Count)
                If Math.Abs(Cross(previous, current, nextPoint)) < 0.0001R AndAlso IsBetween(previous, current, nextPoint) Then
                    vertices.RemoveAt(i)
                    changed = True
                    Exit For
                End If
            Next
        End While
    End Sub

    Private Shared Sub RejectSelfIntersections(vertices As List(Of PointF), originalPoints As PointF())
        For i = 0 To vertices.Count - 1
            Dim a = vertices(i)
            Dim b = vertices((i + 1) Mod vertices.Count)
            For j = i + 1 To vertices.Count - 1
                If j = i OrElse j = (i + 1) Mod vertices.Count OrElse (j + 1) Mod vertices.Count = i Then Continue For
                Dim c = vertices(j)
                Dim d = vertices((j + 1) Mod vertices.Count)
                If SegmentsIntersect(a, b, c, d) Then
                    Throw New ArgumentException("Self-intersecting polygons are not supported.", NameOf(originalPoints))
                End If
            Next
        Next
    End Sub

    Private Shared Function PolygonSignedArea(vertices As IList(Of PointF)) As Double
        Dim area As Double
        For i = 0 To vertices.Count - 1
            Dim a = vertices(i)
            Dim b = vertices((i + 1) Mod vertices.Count)
            area += CDbl(a.X) * b.Y - CDbl(b.X) * a.Y
        Next
        Return area * 0.5R
    End Function

    Private Shared Function Cross(a As PointF, b As PointF, c As PointF) As Double
        Return (CDbl(b.X) - a.X) * (CDbl(c.Y) - a.Y) - (CDbl(b.Y) - a.Y) * (CDbl(c.X) - a.X)
    End Function

    Private Shared Function DistanceSquared(a As PointF, b As PointF) As Double
        Dim dx = CDbl(a.X) - b.X
        Dim dy = CDbl(a.Y) - b.Y
        Return dx * dx + dy * dy
    End Function

    Private Shared Function IsBetween(a As PointF, b As PointF, c As PointF) As Boolean
        Return (CDbl(b.X) - a.X) * (b.X - c.X) + (CDbl(b.Y) - a.Y) * (b.Y - c.Y) <= 0
    End Function

    Private Shared Function IsPointInTriangle(point As PointF, a As PointF, b As PointF, c As PointF, winding As Integer) As Boolean
        Return winding * Cross(a, b, point) >= 0 AndAlso
               winding * Cross(b, c, point) >= 0 AndAlso
               winding * Cross(c, a, point) >= 0
    End Function

    Private Shared Function SegmentsIntersect(a As PointF, b As PointF, c As PointF, d As PointF) As Boolean
        Dim abC = Cross(a, b, c)
        Dim abD = Cross(a, b, d)
        Dim cdA = Cross(c, d, a)
        Dim cdB = Cross(c, d, b)
        If Math.Sign(abC) <> Math.Sign(abD) AndAlso Math.Sign(cdA) <> Math.Sign(cdB) Then Return True
        Return (Math.Abs(abC) < 0.0001R AndAlso IsBetween(a, c, b)) OrElse
               (Math.Abs(abD) < 0.0001R AndAlso IsBetween(a, d, b)) OrElse
               (Math.Abs(cdA) < 0.0001R AndAlso IsBetween(c, a, d)) OrElse
               (Math.Abs(cdB) < 0.0001R AndAlso IsBetween(c, b, d))
    End Function

    Private Shared Function PolygonBounds(points As PointF()) As Rectangle
        Dim left = points.Min(Function(p) p.X)
        Dim top = points.Min(Function(p) p.Y)
        Dim right = points.Max(Function(p) p.X)
        Dim bottom = points.Max(Function(p) p.Y)
        Return Rectangle.FromLTRB(CInt(Math.Floor(left)), CInt(Math.Floor(top)), CInt(Math.Ceiling(right)), CInt(Math.Ceiling(bottom)))
    End Function

    Private Shared Sub ReleaseFrameUpload(frame As BackBufferFrame)
        For Each upload In frame.Uploads
            upload.Dispose()
        Next
        frame.Uploads.Clear()
    End Sub

    Private Function AcquireFrameTarget(index As Integer) As ID3D12Resource
        ' All producers, background consumers and atlas copies are ordered on the same DIRECT queue.
        ' Only allocators and host-written uploads need separate in-flight slots.
        If index > 0 Then Return _frames(0).Resource.QueryInterface(Of ID3D12Resource)()
        Dim desc = ResourceDescription.Texture2D(If(FloatTarget, Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm), CUInt(_size.Width * SampleScale), CUInt(_size.Height * SampleScale), 1, 1, flags:=ResourceFlags.AllowRenderTarget)
        Dim target = _deviceManager.Device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.PixelShaderResource)
        targetBytes = _deviceManager.GetAllocationBytes(target)
        Return target
    End Function

    Private Sub CreateFrameResources(allocator As ID3D12CommandAllocator)
        Dim heapDescription As New DescriptorHeapDescription(DescriptorHeapType.RenderTargetView,
            CUInt(BufferCount), DescriptorHeapFlags.None, 0)
        _rtvHeap = _deviceManager.Device.CreateDescriptorHeap(Of ID3D12DescriptorHeap)(heapDescription)
        _rtvIncrement = CInt(_deviceManager.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView))
        _frames = New BackBufferFrame(BufferCount - 1) {}
        Dim handle = _rtvHeap.GetCPUDescriptorHandleForHeapStart()
        For i = 0 To BufferCount - 1
            Dim frame As New BackBufferFrame With {
                .Resource = AcquireFrameTarget(i),
                .Rtv = handle
            }
            _deviceManager.Device.CreateRenderTargetView(frame.Resource, Nothing, frame.Rtv)
            _frames(i) = frame
            handle.Ptr = New UIntPtr(handle.Ptr.ToUInt64() + CULng(_rtvIncrement))
        Next
        _commandList = _deviceManager.Device.CreateCommandList(Of ID3D12GraphicsCommandList)(
            0, CommandListType.Direct, allocator, Nothing)
    End Sub

    Private Function TakeGlyphResources() As Action
        Dim retiredBatches = glyphs
        Dim retiredPages = glyphPages
        glyphs = New Dictionary(Of Object, D3D12_ImagePipeline.GlyphBatch)()
        glyphPages = New List(Of D3D12_GlyphPage)()
        glyphBytes = 0
        glyphPageBytes = 0
        submittedPageCount = 0
        unpublishedGlyphs.Clear()
        Return Sub()
                   For Each batch In retiredBatches.Values
                       batch.Dispose()
                   Next
                   For Each page In retiredPages
                       page.Dispose()
                   Next
               End Sub
    End Function

    Private Function TakeFrameResources(Optional keepGlyphs As Boolean = False) As Action
        Dim frames = _frames
        If frames IsNot Nothing Then
            For Each frame In frames
                If frame IsNot Nothing Then _deviceManager.UntrackUploads(frame)
            Next
        End If
        Dim list = _commandList
        Dim retiredTiming = frameTiming
        Dim rtv = _rtvHeap
        Dim resolveRtv = resolveHeap
        Dim resolvedTexture = resolved
        Dim readback = designerReadback
        Dim retiredTitle = titleBase
        titleBase = Nothing
        titleBaseKey = Nothing
        pendingTitleKey = Nothing
        titleBytes = 0
        designerReadback = Nothing
        _frames = Nothing
        _commandList = Nothing
        frameTiming = Nothing
        _rtvHeap = Nothing
        resolveHeap = Nothing
        resolved = Nothing
        contentPublished = False
        slotIndex = 0
        targetBytes = 0
        resolvedBytes = 0
        imagePipeline = Nothing
        _rectanglePipeline = Nothing
        Dim releaseGlyphs = If(keepGlyphs, Nothing, TakeGlyphResources())
        Return Sub()
                   releaseGlyphs?.Invoke()
                   list?.Dispose()
                   retiredTiming?.Dispose()
                   If frames IsNot Nothing Then
                       For Each frame In frames
                           If frame Is Nothing Then Continue For
                           ReleaseFrameUpload(frame)
                           frame.UploadArena.Dispose()
                           frame.DescriptorArena.Dispose()
                           frame.Resource?.Dispose()
                       Next
                   End If
                   resolveRtv?.Dispose()
                   resolvedTexture?.Dispose()
                   readback?.Dispose()
                   retiredTitle?.Dispose()
                   rtv?.Dispose()
               End Sub
    End Function

    Private ReadOnly Property CacheBytes As Long Implements D3D_IRenderCacheOwner.CacheBytes
        Get
            Return targetBytes + resolvedBytes + parkedBytes + glyphBytes + glyphPageBytes + titleBytes
        End Get
    End Property

    Private ReadOnly Property EvictionPriority As Integer Implements D3D_IRenderCachePriority.EvictionPriority
        Get
            ' Rebuildable glyph coverage has the same priority as other texture caches.
            Return If(CanTrim() AndAlso CanEvictParked(), -1, 0)
        End Get
    End Property

    Private Function CanTrim() As Boolean
        Return Environment.CurrentManagedThreadId = _ownerThread AndAlso Not _disposed AndAlso
            recordingFrame Is Nothing AndAlso Not D3D_V5Presentation.IsRendering
    End Function

    Private Function TitleOverBudget() As Boolean
        Return titleBytes > GlobalOptions.GpuCacheBudgetBytes \ 64
    End Function

    Private Function CanEvictParked() As Boolean
        Return parkedContent IsNot Nothing AndAlso Not D3D_ControlTreeWalker.IsEffectivelyVisible(_owner) AndAlso
            Not D3D12_BackgroundDependencies.HasVisibleConsumers(_owner)
    End Function

    Private ReadOnly Property OldestUseTick As Long Implements D3D_IRenderCacheOwner.OldestUseTick
        Get
            If Not CanTrim() Then Return Long.MaxValue
            If TitleOverBudget() Then Return 0
            If CanEvictParked() Then Return lastSurfaceUse
            Return If(glyphs.Count > 0 OrElse glyphPages.Count > 0, lastGlyphUse, Long.MaxValue)
        End Get
    End Property

    Private Function TrimOldest() As Boolean Implements D3D_IRenderCacheOwner.TrimOldest
        If Not CanTrim() Then Return False
        If TitleOverBudget() Then
            DropTitleBase()
            Return True
        End If
        If CanEvictParked() Then
            D3D12StartupDispatch.SuspendPresentation(_owner)
            Return True
        End If
        If glyphs.Count = 0 AndAlso glyphPages.Count = 0 Then Return False
        _deviceManager.RetireSubmittedResources(TakeGlyphResources())
        Return True
    End Function

    Friend Sub InvalidateScaleResources()
        If Not CanTrim() OrElse (glyphs.Count = 0 AndAlso glyphPages.Count = 0) Then Return
        _deviceManager.RetireSubmittedResources(TakeGlyphResources())
    End Sub

    Friend Sub ReleaseOptionalCaches() Implements D3D_IOptionalRenderCacheOwner.ReleaseOptionalCaches
        If Not CanTrim() Then Return
        lastSolidImage = Nothing
        DropTitleBase()
        If CanEvictParked() Then
            D3D12StartupDispatch.SuspendPresentation(_owner)
            Return
        End If
        InvalidateScaleResources()
    End Sub

    Private Sub ReleaseAllBudgeted() Implements D3D_IRenderCacheOwner.ReleaseAll
        If CanTrim() Then D3D12StartupDispatch.SuspendPresentation(_owner)
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        If _disposed Then Return
        _disposed = True
        _framePublishedToAtlas = False
        If _frames IsNot Nothing OrElse _commandList IsNot Nothing Then _deviceManager.RetireSubmittedResources(TakeFrameResources())
        If glyphs.Count > 0 OrElse glyphPages.Count > 0 Then _deviceManager.RetireSubmittedResources(TakeGlyphResources())
        ReleaseParkedContent()
        _handle = IntPtr.Zero
        GC.SuppressFinalize(Me)
    End Sub
End Class
