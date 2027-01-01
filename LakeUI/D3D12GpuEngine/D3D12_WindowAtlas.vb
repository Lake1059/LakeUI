Imports SharpGen.Runtime
Imports Vortice.Direct3D12
Imports Vortice.DirectComposition
Imports Vortice.DXGI
Imports System.Runtime.InteropServices

' Child HWNDs in the same presentation group sample independent rectangles in one flip chain.
Friend NotInheritable Class D3D12_WindowAtlas
    Implements IDisposable, D3D_IRenderCacheOwner

    Private NotInheritable Class Slot
        Public Presenter As D3D12_CompositionPresenter
        Public Target As IDCompositionTarget
        Public Visual As IDCompositionVisual
        Public PendingRegions(1) As Rectangle
        Public ReadOnly CandidatePositions As Integer() = {-1, -1}
        Public Bounds As Rectangle
        Public NeedsBinding As Boolean = True
        Public VisualDirty As Boolean
        Public SharedRegion As Boolean
        Public Revision As Long
    End Class

    Private NotInheritable Class LayoutPlan
        Public ReadOnly Slots As Slot()
        Public ReadOnly Bounds As Rectangle()
        Public ReadOnly Capacity As Size
        Public ReadOnly ProducerCount As Integer
        Public ReadOnly OutputFormat As Format

        Public Sub New(slots As Slot(), bounds As Rectangle(), capacity As Size, outputFormat As Format, producerCount As Integer)
            Me.Slots = slots
            Me.Bounds = bounds
            Me.Capacity = capacity
            Me.OutputFormat = outputFormat
            Me.ProducerCount = producerCount
        End Sub

        Public Function Matches(requested As Format) As Boolean
            If requested <> OutputFormat Then Return False
            For i = 0 To Slots.Length - 1
                Dim size = Slots(i).Presenter.BufferSize
                If size.Width <> Bounds(i).Width OrElse size.Height <> Bounds(i).Height Then Return False
            Next
            Return True
        End Function
    End Class

    Private ReadOnly manager As D3D12_DeviceManager
    Private ReadOnly composition As IDCompositionDevice
    Private ReadOnly factory As IDXGIFactory2
    Private ReadOnly slots As New Dictionary(Of D3D12_CompositionPresenter, Slot)()
    Private ReadOnly floatOutputs As New HashSet(Of D3D12_CompositionPresenter)()
    Private ReadOnly pending As New HashSet(Of D3D12_CompositionPresenter)()
    Private ReadOnly awaitingCommit As New HashSet(Of D3D12_CompositionPresenter)()
    Private ReadOnly copyCandidates As List(Of Slot)() = {New List(Of Slot)(), New List(Of Slot)()}
    Private deferredRecordings As HashSet(Of Control)
    Private chain As IDXGISwapChain3
    Private chainRetirementPending As Integer
    Private Shared nextTimingEpoch As Integer
    Private timingEpoch As Integer
    Private acceptedTimingKey As Long
    Private lastTracedPresent As UInteger
    <DllImport("user32.dll")>
    Private Shared Function IsIconic(hwnd As IntPtr) As <MarshalAs(UnmanagedType.Bool)> Boolean
    End Function
    Private layoutNeedsCommit As Boolean
    Private preparedIndex As Integer = -1
    Private preparedOutdated As Boolean
    Private ReadOnly preparedSlots As New Dictionary(Of Slot, Long)()
    Private ReadOnly copied As New List(Of Vortice.RawRect)()
    Private preparedParameters As PresentParameters
    Private ReadOnly copiedSlots As New List(Of Slot)()
    Private ReadOnly parallelCopies(1) As D3D12_AtlasCopyRecorder

    Friend ReadOnly Property LastCopyRecorderCount As Integer
        Get
            Return lastCopyRecorders
        End Get
    End Property
    Private lastCopyRecorders As Integer
    Private disposed As Integer

    Friend Property CopyProbe As Action(Of ID3D12Resource, Vortice.RawRect())
    Friend ReadOnly Property LastCopyCandidateCount As Integer
        Get
            Return lastCopyCandidateCountValue
        End Get
    End Property
    Private lastCopyCandidateCountValue As Integer
    Friend Property ForcePresentBusyCount As Integer

    Friend ReadOnly Property HasPendingPublication As Boolean
        Get
            Return pending.Count > 0 OrElse awaitingCommit.Count > 0
        End Get
    End Property
    Private atlasSize As Size
    Private atlasBytes As Long
    Private activeFormat As Format = Format.B8G8R8A8_UNorm
    Private rtvHeap As ID3D12DescriptorHeap
    Private ReadOnly descriptors As D3D12_DescriptorArena() = {New D3D12_DescriptorArena(), New D3D12_DescriptorArena()}
    Private ReadOnly conversions As List(Of IDisposable)() = {New List(Of IDisposable)(), New List(Of IDisposable)()}
    Friend ReadOnly Property ColorSpace As ColorSpaceType
        Get
            Return If(activeFormat = Format.R16G16B16A16_Float, ColorSpaceType.RgbFullG10NoneP709, ColorSpaceType.RgbFullG22NoneP709)
        End Get
    End Property

    Private Function RequestedFormat() As Format
        For Each presenter In floatOutputs
            If presenter.OwnerControl.Visible Then Return Format.R16G16B16A16_Float
        Next
        Return Format.B8G8R8A8_UNorm
    End Function

    Private allocators(1) As ID3D12CommandAllocator
    Private buffers(1) As ID3D12Resource
    Private fences(1) As Long
    Private copyTiming As D3D12_TimestampReadback
    Private copyTimingUnavailable As Boolean
    Private ReadOnly copySubmittedQpc(1) As Long
    Private commands As ID3D12GraphicsCommandList
    Private layoutDirty As Boolean = True
    Private deferredLayout As LayoutPlan
    Friend ReadOnly Property Count As Integer
        Get
            Return slots.Count
        End Get
    End Property

    Friend ReadOnly Property GroupKey As (Host As Control, Page As Control, Chrome As Boolean)

    Friend Function MatchesGroup(key As (Host As Control, Page As Control, Chrome As Boolean)) As Boolean
        Return GroupKey.Host Is key.Host AndAlso GroupKey.Page Is key.Page AndAlso GroupKey.Chrome = key.Chrome
    End Function

    Friend ReadOnly Property Host As Control
        Get
            Return GroupKey.Host
        End Get
    End Property

    Friend ReadOnly Property IsHostMinimized As Boolean
        Get
            Return TypeOf Host Is Form AndAlso Host.IsHandleCreated AndAlso IsIconic(Host.Handle)
        End Get
    End Property

    Friend Function TryGetCompositionTiming(ByRef timing As Vortice.DirectComposition.FrameStatistics) As Boolean
        Return composition.GetFrameStatistics(timing).Success
    End Function

    Friend Function HasPublicationFor(presenter As D3D12_CompositionPresenter) As Boolean
        Return pending.Contains(presenter) OrElse awaitingCommit.Contains(presenter)
    End Function

    Friend Sub New(manager As D3D12_DeviceManager, key As (Host As Control, Page As Control, Chrome As Boolean))
        Me.manager = manager
        Me.GroupKey = key
        factory = Global.Vortice.DXGI.DXGI.CreateDXGIFactory2(Of IDXGIFactory2)(False)
        composition = DComp.DCompositionCreateDevice2(Of IDCompositionDevice)(Nothing)
        D3D_GpuCache.Register(Me)
        If TypeOf host Is Form Then AddHandler host.Resize, AddressOf HostResized
    End Sub

    Private Sub HostResized(sender As Object, e As EventArgs)
        D3D12StartupDispatch.ResumeMinimizedAtlas(Me)
    End Sub

    Friend ReadOnly Property HasDeferredRecordings As Boolean
        Get
            Return deferredRecordings IsNot Nothing AndAlso deferredRecordings.Count > 0
        End Get
    End Property

    Friend Sub DeferRecording(owner As Control)
        If deferredRecordings Is Nothing Then deferredRecordings = New HashSet(Of Control)()
        deferredRecordings.Add(owner)
    End Sub

    Friend Sub ForgetDeferredRecording(owner As Control)
        deferredRecordings?.Remove(owner)
    End Sub

    Friend Function TakeDeferredRecordings() As Control()
        If Not HasDeferredRecordings Then Return Array.Empty(Of Control)()
        Dim owners = deferredRecordings.ToArray()
        deferredRecordings.Clear()
        Return owners
    End Function

    Friend Sub Attach(presenter As D3D12_CompositionPresenter)
        Dim slot As New Slot With {.Presenter = presenter}
        Try
            composition.CreateTargetForHwnd(presenter.WindowHandle, False, slot.Target).CheckError()
            composition.CreateVisual(slot.Visual).CheckError()
            slot.Target.SetRoot(slot.Visual).CheckError()
            slots.Add(presenter, slot)
            If presenter.FloatOutput Then floatOutputs.Add(presenter)
            deferredLayout = Nothing
            layoutDirty = True
        Catch
            slot.Visual?.Dispose()
            slot.Target?.Dispose()
            Throw
        End Try
    End Sub

    Friend Sub Detach(presenter As D3D12_CompositionPresenter)
        ForgetDeferredRecording(presenter.OwnerControl)
        Dim slot As Slot = Nothing
        If Not slots.Remove(presenter, slot) Then Return
        If presenter.FloatOutput Then floatOutputs.Remove(presenter)
        pending.Remove(presenter)
        awaitingCommit.Remove(presenter)
        For index = 0 To copyCandidates.Length - 1
            SetCopyDamage(slot, index, Rectangle.Empty)
        Next
        InvalidatePreparedCopies()
        deferredLayout = Nothing
        layoutDirty = True
        Try
            slot.Target.SetRoot(Nothing).CheckError()
            slot.Visual.SetContent(Nothing).CheckError()
            composition.Commit().CheckError()
        Catch ex As Exception
            ' A destroyed HWND cannot keep its target alive. The next layout commit
            ' also submits the detach for any remaining slots.
            System.Diagnostics.Trace.TraceWarning("DX12 atlas detach: {0}", ex.Message)
        Finally
            slot.Visual.Dispose()
            slot.Target.Dispose()
        End Try
    End Sub

    Friend Sub UpdateOutputFormat(presenter As D3D12_CompositionPresenter)
        If presenter.FloatOutput Then
            floatOutputs.Add(presenter)
        Else
            floatOutputs.Remove(presenter)
        End If
    End Sub

    Friend ReadOnly Property CanCompositeOverlay As Boolean
        Get
            Return floatOutputs.Count = 0 AndAlso Not GlobalOptions.HDR.Enabled
        End Get
    End Property

    Friend Function GetSlotBounds(presenter As D3D12_CompositionPresenter) As Rectangle
        Return slots(presenter).Bounds
    End Function

    Friend Sub ViewChanged(presenter As D3D12_CompositionPresenter)
        slots(presenter).NeedsBinding = True
        deferredLayout = Nothing
        layoutDirty = True
        InvalidatePreparedCopies()
    End Sub

    Friend Sub Stage(presenter As D3D12_CompositionPresenter, region As Rectangle)
        Dim slot = slots(presenter)
        If slot.Bounds.Size <> presenter.OwnerControl.ClientSize Then layoutDirty = True
        For index = 0 To 1
            Dim previous = slot.PendingRegions(index)
            SetCopyDamage(slot, index, If(previous.IsEmpty, region, Rectangle.Union(previous, region)))
        Next
        pending.Add(presenter)
        slot.Revision += 1
        preparedOutdated = True
        D3D12StartupDispatch.QueueAtlas(Me)
    End Sub

    Private Sub SetCopyDamage(slot As Slot, index As Integer, damage As Rectangle)
        slot.PendingRegions(index) = damage
        Dim position = slot.CandidatePositions(index)
        Dim candidates = copyCandidates(index)
        If Not damage.IsEmpty Then
            If position >= 0 Then Return
            slot.CandidatePositions(index) = candidates.Count
            candidates.Add(slot)
        ElseIf position >= 0 Then
            ' Atlas regions do not overlap. Swap removal keeps the next sparse scan dense.
            Dim last = candidates.Count - 1
            If position <> last Then
                Dim moved = candidates(last)
                candidates(position) = moved
                moved.CandidatePositions(index) = position
            End If
            candidates.RemoveAt(last)
            slot.CandidatePositions(index) = -1
        End If
    End Sub

    Private Function TryArrange(requested As Format) As Boolean
        Dim plan = deferredLayout
        deferredLayout = Nothing
        If plan Is Nothing OrElse Not plan.Matches(requested) Then
            ' A transparent content host still needs a visual for its HWND, but not
            ' a second pair of swap-chain rectangles. Pack only the producers.
            Dim views As New List(Of Slot)()
            Dim producers As New List(Of Slot)()
            For Each candidate In slots.Values
                Dim parent = candidate.Presenter.ViewParent
                If parent IsNot Nothing AndAlso parent.ViewParent Is Nothing AndAlso candidate.Presenter.ViewOverlay.Ink.A = 0 AndAlso
                   slots.ContainsKey(parent) AndAlso parent.RetainedContent IsNot Nothing AndAlso
                   parent.RetainedContent.NativePointer = candidate.Presenter.RetainedContent.NativePointer Then
                    views.Add(candidate)
                Else
                    producers.Add(candidate)
                End If
            Next
            Dim ordered = producers.ToArray()
            Dim sizes = Array.ConvertAll(ordered, Function(slot) New Size(slot.Presenter.BufferSize.Width, slot.Presenter.BufferSize.Height))
            ' fwidth in the rounded-corner shader is evaluated in 2x2 pixel quads.
            ' Preserve the original local quad phase when blending into the atlas.
            For i = 0 To ordered.Length - 1
                If ordered(i).Presenter.ViewOverlay.Radius > 0 Then sizes(i) = New Size(sizes(i).Width + 1, sizes(i).Height + 1)
            Next
            Dim bounds As Rectangle() = Nothing
            Dim packed = PackSlots(sizes, bounds)
            For i = 0 To ordered.Length - 1
                If ordered(i).Presenter.ViewOverlay.Radius <= 0 Then Continue For
                Dim r = bounds(i)
                bounds(i) = New Rectangle(r.X + (r.X And 1), r.Y + (r.Y And 1), r.Width - 1, r.Height - 1)
            Next
            If views.Count > 0 Then
                ReDim Preserve bounds(ordered.Length + views.Count - 1)
                For i = 0 To views.Count - 1
                    Dim view = views(i).Presenter
                    Dim origin = bounds(Array.IndexOf(ordered, slots(view.ViewParent))).Location
                    origin.Offset(view.ViewOffset)
                    bounds(ordered.Length + i) = New Rectangle(origin, New Size(view.BufferSize.Width, view.BufferSize.Height))
                Next
                ordered = ordered.Concat(views).ToArray()
            End If
            Dim capacity = ChooseBufferSize(packed, If(requested = Format.R16G16B16A16_Float, 8, 4))
            plan = New LayoutPlan(ordered, bounds, capacity, requested, producers.Count)
        End If
        Dim rebuild = plan.Capacity <> atlasSize OrElse requested <> activeFormat OrElse chain Is Nothing
        If rebuild Then
            If Not CanReplaceChain() Then
                deferredLayout = plan
                Return False
            End If
            RebuildChain(plan.Capacity, requested)
        End If
        For i = 0 To plan.Slots.Length - 1
            Dim slot = plan.Slots(i)
            Dim r = plan.Bounds(i)
            Dim sharedView = i >= plan.ProducerCount
            If Not slot.NeedsBinding AndAlso slot.Bounds = r AndAlso slot.SharedRegion = sharedView Then Continue For
            slot.SharedRegion = sharedView
            slot.VisualDirty = True
            slot.Bounds = r
            slot.NeedsBinding = False
            Dim damage As New Rectangle(Point.Empty, r.Size)
            If sharedView Then
                ' A new visual can be the only dirty member. Publish its producer to
                ' preserve the normal Present/Commit acknowledgement sequence.
                Dim producer = slots(slot.Presenter.ViewParent)
                Stage(producer.Presenter, New Rectangle(slot.Presenter.ViewOffset, r.Size))
                damage = Rectangle.Empty
            End If
            For index = 0 To copyCandidates.Length - 1
                SetCopyDamage(slot, index, damage)
            Next
            If slot.Presenter.RetainedContent IsNot Nothing Then pending.Add(slot.Presenter)
            layoutNeedsCommit = True
        Next
        layoutDirty = False
        InvalidatePreparedCopies()
        Return True
    End Function

    Private Function CanReplaceChain() As Boolean
        Return RenderBackendSwitching.InTransition OrElse Threading.Volatile.Read(chainRetirementPending) = 0
    End Function

    Friend Shared Function PackSlots(sizes As Size(), ByRef bounds As Rectangle()) As Size
        Const maxDimension As Integer = 16384
        Dim area = Long.MaxValue
        Dim atlas As Size
        Dim positions(sizes.Length - 1) As Rectangle
        bounds = New Rectangle(sizes.Length - 1) {}
        ' Test both shelf orientations. Tall/narrow controls and short/wide controls otherwise
        ' waste opposite edges of the atlas. Every candidate starts from an empty shelf.
        For orientation = 0 To 1
            Dim transpose = orientation = 1
            Dim ordered = Enumerable.Range(0, sizes.Length).OrderByDescending(Function(i) If(transpose, sizes(i).Width, sizes(i).Height)).ToArray()
            Dim widest = sizes.Max(Function(size) If(transpose, size.Height, size.Width))
            If widest > maxDimension Then Continue For
            Dim widths As New HashSet(Of Integer) From {widest}
            Dim widthLimit = Math.Min(maxDimension, Math.Max(8192, widest))
            For Each i In ordered
                Dim slotWidth = If(transpose, sizes(i).Height, sizes(i).Width)
                For Each existing In widths.ToArray()
                    If existing + slotWidth <= widthLimit Then widths.Add(existing + slotWidth)
                    If widths.Count >= 128 Then Exit For
                Next
                If widths.Count >= 128 Then Exit For
            Next
            ' A few tall panels mixed with short strips leave holes between shelves.
            ' Bound the extra search; large trees still use the linear shelf pass below.
            If sizes.Length <= 48 Then
                For Each width In widths.Take(8)
                    Dim packed = PackBottomLeft(sizes, ordered, positions, width, transpose)
                    Dim candidateArea = CLng(packed.Width) * packed.Height
                    If packed.Width > maxDimension OrElse packed.Height > maxDimension OrElse candidateArea >= area Then Continue For
                    area = candidateArea
                    atlas = packed
                    Array.Copy(positions, bounds, positions.Length)
                Next
            End If
            widths.Add(widthLimit)
            For Each width In widths
                Dim x As Integer = 0, y As Integer = 0, row As Integer = 0, usedWidth As Integer = 0
                For Each i In ordered
                    Dim size = sizes(i)
                    Dim w = If(transpose, size.Height, size.Width)
                    Dim h = If(transpose, size.Width, size.Height)
                    If x + w > width Then
                        x = 0
                        y += row
                        row = 0
                    End If
                    positions(i) = If(transpose, New Rectangle(y, x, h, w), New Rectangle(x, y, w, h))
                    x += w
                    usedWidth = Math.Max(usedWidth, x)
                    row = Math.Max(row, h)
                Next
                Dim height = y + row
                Dim candidateArea = CLng(usedWidth) * height
                If height > maxDimension OrElse candidateArea >= area Then Continue For
                area = candidateArea
                atlas = If(transpose, New Size(height, usedWidth), New Size(usedWidth, height))
                Array.Copy(positions, bounds, positions.Length)
            Next
        Next
        If atlas.IsEmpty Then Throw New NotSupportedException("Visible HWND textures exceed the DX12 atlas dimensions.")
        Return atlas
    End Function

    Private Shared Function PackBottomLeft(sizes As Size(), ordered As Integer(), positions As Rectangle(), limit As Integer, transpose As Boolean) As Size
        Dim usedWidth = 0, usedHeight = 0
        For index = 0 To ordered.Length - 1
            Dim i = ordered(index)
            Dim w = If(transpose, sizes(i).Height, sizes(i).Width)
            Dim h = If(transpose, sizes(i).Width, sizes(i).Height)
            Dim bestX = 0, bestY = Integer.MaxValue
            ' Try the left edge and every previously placed right edge. For each x,
            ' the highest occupied bottom across the entire span is a safe placement.
            For edge As Integer = -1 To index - 1
                Dim x = If(edge < 0, 0, positions(ordered(edge)).Right)
                If x + w > limit Then Continue For
                Dim y = 0
                For j = 0 To index - 1
                    Dim other = positions(ordered(j))
                    If x < other.Right AndAlso x + w > other.Left Then y = Math.Max(y, other.Bottom)
                    If y > bestY Then Exit For
                Next
                If y < bestY OrElse (y = bestY AndAlso x < bestX) Then
                    bestX = x
                    bestY = y
                End If
            Next
            positions(i) = New Rectangle(bestX, bestY, w, h)
            usedWidth = Math.Max(usedWidth, bestX + w)
            usedHeight = Math.Max(usedHeight, bestY + h)
        Next
        If Not transpose Then Return New Size(usedWidth, usedHeight)
        For i = 0 To positions.Length - 1
            Dim r = positions(i)
            positions(i) = New Rectangle(r.Y, r.X, r.Height, r.Width)
        Next
        Return New Size(usedHeight, usedWidth)
    End Function

    Private Function ChooseBufferSize(content As Size, pixelBytes As Integer) As Size
        Const maxExtraBytes As Long = 2L * 1024 * 1024
        Dim contentArea = CLng(content.Width) * content.Height
        Dim slack = CLng(atlasSize.Width) * atlasSize.Height - contentArea
        If atlasSize.Width >= content.Width AndAlso atlasSize.Height >= content.Height AndAlso
           slack * pixelBytes * 2 <= maxExtraBytes AndAlso slack <= contentArea Then Return atlasSize

        ' Preserve modest headroom during live resize, bounded across both swap buffers.
        Dim rounded As New Size((content.Width + 31) And Not 31, (content.Height + 31) And Not 31)
        Dim roundedSlack = CLng(rounded.Width) * rounded.Height - contentArea
        Return If(roundedSlack * pixelBytes * 2 <= maxExtraBytes AndAlso roundedSlack <= contentArea, rounded, content)
    End Function

    Private Sub ReleaseChainBuffers()
        rtvHeap?.Dispose()
        rtvHeap = Nothing
        For i = 0 To 1
            ReleaseConversions(i)
            buffers(i)?.Dispose()
            buffers(i) = Nothing
            fences(i) = 0
            copySubmittedQpc(i) = 0
        Next
    End Sub

    Private Sub RebuildChain(size As Size, format As Format)
        Dim desc As New SwapChainDescription1(CUInt(size.Width), CUInt(size.Height), format, False,
            Usage.RenderTargetOutput, 2, Scaling.Stretch, SwapEffect.FlipSequential, AlphaMode.Premultiplied, SwapChainFlags.None)
        Dim nextChain As IDXGISwapChain3 = Nothing
        Dim nextBuffers(1) As ID3D12Resource
        Dim nextHeap As ID3D12DescriptorHeap = Nothing
        Try
            Using created = factory.CreateSwapChainForComposition(manager.DirectQueue, desc, Nothing)
                nextChain = created.QueryInterface(Of IDXGISwapChain3)()
            End Using
            nextChain.SetColorSpace1(If(format = Format.R16G16B16A16_Float, ColorSpaceType.RgbFullG10NoneP709, ColorSpaceType.RgbFullG22NoneP709))
            For i = 0 To 1
                nextBuffers(i) = nextChain.GetBuffer(Of ID3D12Resource)(CUInt(i))
            Next
            If format = Format.R16G16B16A16_Float Then nextHeap = CreateAtlasViews(nextBuffers)
        Catch
            nextHeap?.Dispose()
            For Each buffer In nextBuffers
                buffer?.Dispose()
            Next
            nextChain?.Dispose()
            Throw
        End Try

        Dim oldChain = chain
        Dim oldBuffers = buffers
        Dim oldHeap = rtvHeap
        chain = nextChain
        timingEpoch = Threading.Interlocked.Increment(nextTimingEpoch)
        acceptedTimingKey = 0
        lastTracedPresent = 0UI
        buffers = nextBuffers
        rtvHeap = nextHeap
        activeFormat = format
        atlasSize = size
        atlasBytes = manager.GetAllocationBytes(nextBuffers(0)) * nextBuffers.Length
        For Each slot In slots.Values
            slot.NeedsBinding = True
        Next
        ' The visuals keep displaying the previous chain until the new frame is committed.
        If oldChain IsNot Nothing Then
            Threading.Interlocked.Increment(chainRetirementPending)
            manager.RetireAfterGpu(Sub()
                                       Try
                                           oldHeap?.Dispose()
                                           For Each buffer In oldBuffers
                                               buffer?.Dispose()
                                           Next
                                           oldChain.Dispose()
                                       Finally
                                           Threading.Interlocked.Decrement(chainRetirementPending)
                                       End Try
                                   End Sub)
        End If
    End Sub

    Private Sub EnsureCopyCommands()
        If commands IsNot Nothing Then Return
        For i = 0 To 1
            If allocators(i) Is Nothing Then allocators(i) = manager.Device.CreateCommandAllocator(Of ID3D12CommandAllocator)(CommandListType.Direct)
        Next
        Dim createdCommands = manager.Device.CreateCommandList(Of ID3D12GraphicsCommandList)(0, CommandListType.Direct, allocators(0), Nothing)
        Try
            createdCommands.Close()
            commands = createdCommands
        Catch
            createdCommands.Dispose()
            Throw
        End Try
    End Sub

    Friend Function TryRebuildPresentation() As Boolean
        If Not CanReplaceChain() Then Return False
        Dim lastFence = fences.Max()
        ' A recovering host must not hold up unrelated atlases in the steady-state flush.
        If Not If(RenderBackendSwitching.InTransition,
                  manager.WaitForFence(lastFence, D3D12_DeviceManager.FrameWait),
                  manager.IsFenceComplete(lastFence)) Then Return False
        pending.UnionWith(awaitingCommit)
        awaitingCommit.Clear()
        deferredLayout = Nothing
        layoutDirty = True
        layoutNeedsCommit = False
        InvalidatePreparedCopies()
        ReleaseChainBuffers()
        chain?.Dispose()
        chain = Nothing
        atlasSize = Size.Empty
        atlasBytes = 0
        Return True
    End Function

    Friend Function Flush(Optional ByRef busy As Boolean = False) As Boolean
        busy = False
        FinishCompositionCommit()
        If pending.Count = 0 Then Return True
        Dim requested = RequestedFormat()
        If requested <> activeFormat Then layoutDirty = True
        If layoutDirty AndAlso Not TryArrange(requested) Then
            D3D_RefreshDiagnostics.Record(D3D_RefreshDiagnostics.Start(), "Dx12AtlasChainRetirementBusy", Host)
            busy = True
            Return False
        End If
        Dim index = CInt(chain.CurrentBackBufferIndex)
        If index <> preparedIndex OrElse preparedOutdated Then
            ' A pending layout stays staged until its buffer can be updated and presented.
            If Not If(RenderBackendSwitching.InTransition,
                      manager.WaitForFence(fences(index), D3D12_DeviceManager.FrameWait),
                      manager.IsFenceComplete(fences(index))) Then
                D3D_RefreshDiagnostics.Record(D3D_RefreshDiagnostics.Start(), "Dx12AtlasFenceBusy", Host)
                If D3D_FrameTimeline.Log.IsEnabled() Then D3D_FrameTimeline.Log.GpuBusy(Host.Handle.ToInt64(), 2, Stopwatch.GetTimestamp())
                busy = True
                Return False
            End If
            If index <> preparedIndex Then InvalidatePreparedCopies()
            RecordCopies(index)
            If preparedSlots.Count = 0 Then Return True
        End If

        Dim flags = PresentFlags.DoNotWait
        Dim result As Result
        Dim presentStarted = D3D_RefreshDiagnostics.Start()
        Dim tracePresent = D3D_FrameTimeline.Log.IsEnabled()
        Dim traceHwnd = If(tracePresent, Host.Handle.ToInt64(), 0L)
        If tracePresent Then D3D_FrameTimeline.Log.PresentStarted(traceHwnd, 0, Stopwatch.GetTimestamp())
        If ForcePresentBusyCount > 0 Then
            ForcePresentBusyCount -= 1
            result = New Result(&H887A000A)
        ElseIf layoutNeedsCommit Then
            result = chain.Present(0, flags)
        Else
            result = chain.Present1(0, flags, preparedParameters)
        End If
        If tracePresent Then D3D_FrameTimeline.Log.AtlasPresent(traceHwnd, result.Code, Stopwatch.GetTimestamp())
        If result.Code = &H887A000A Then ' DXGI_ERROR_WAS_STILL_DRAWING
            D3D_RefreshDiagnostics.Record(presentStarted, "Dx12AtlasPresentBusy", Host)
            busy = True
            Return False
        End If
        result.CheckError()
        D3D_RefreshDiagnostics.Record(presentStarted, If(result.Code = 0, "Dx12AtlasPresent", "Dx12AtlasPresentStatus"), Host)
        If result.Code <> 0 Then Return False ' Status, e.g. occluded or changing display mode.
        acceptedTimingKey = 0
        If tracePresent Then
            Try
                acceptedTimingKey = (CLng(timingEpoch) << 32) Or CLng(chain.LastPresentCount)
            Catch ex As SharpGenException
                ' Diagnostics must not affect the publication of an accepted buffer.
            End Try
            If acceptedTimingKey <> 0 Then D3D_FrameTimeline.Log.AtlasPresentAccepted(traceHwnd, acceptedTimingKey, Stopwatch.GetTimestamp())
        End If
        ' Only an accepted Present consumes buffer damage and logical publication.
        For Each slot In preparedSlots.Keys
            SetCopyDamage(slot, index, Rectangle.Empty)
        Next
        InvalidatePreparedCopies()
        awaitingCommit.UnionWith(pending)
        pending.Clear()
        FinishCompositionCommit()
        If tracePresent Then TraceSwapChainTiming(traceHwnd)
        Return True
    End Function

    Private Sub TraceSwapChainTiming(hwnd As Long)
        Dim stats As Vortice.DXGI.FrameStatistics
        Dim success As Boolean
        Try
            success = chain IsNot Nothing AndAlso chain.GetFrameStatistics(stats).Success
        Catch ex As SharpGenException
            ' An optional statistics query must not turn a published frame into a failed frame.
        End Try
        If Not success OrElse stats.PresentCount = 0UI OrElse stats.PresentRefreshCount = 0UI OrElse stats.SyncQPCTime <= 0 Then
            If lastTracedPresent <> 0UI Then D3D_FrameTimeline.Log.AtlasTimingBreak(hwnd, timingEpoch, Stopwatch.GetTimestamp())
            lastTracedPresent = 0UI
            Return
        End If
        If stats.PresentCount = lastTracedPresent Then Return
        Dim qpc = Stopwatch.GetTimestamp()
        If stats.PresentCount < lastTracedPresent Then D3D_FrameTimeline.Log.AtlasTimingBreak(hwnd, timingEpoch, qpc)
        lastTracedPresent = stats.PresentCount
        Dim key = (CLng(timingEpoch) << 32) Or CLng(stats.PresentCount)
        D3D_FrameTimeline.Log.AtlasTimingSample(hwnd, key, qpc)
        D3D_FrameTimeline.Log.AtlasTimingRefreshCount(hwnd, CLng(stats.PresentRefreshCount), qpc)
    End Sub

    Private Sub FinishCompositionCommit()
        If awaitingCommit.Count = 0 Then Return
        If layoutNeedsCommit Then
            ' Detach commits the whole DComp device, even while Present is busy. Never
            ' queue a new chain or crop until DXGI has accepted its matching pixels.
            For Each slot In slots.Values
                If Not slot.VisualDirty Then Continue For
                Dim r = slot.Bounds
                slot.Visual.SetContent(chain).CheckError()
                slot.Visual.SetClip(New Vortice.RawRectF(r.Left, r.Top, r.Right, r.Bottom)).CheckError()
                slot.Visual.SetOffsetX(CSng(-r.Left)).CheckError()
                slot.Visual.SetOffsetY(CSng(-r.Top)).CheckError()
                slot.VisualDirty = False
            Next
            composition.Commit().CheckError()
            layoutNeedsCommit = False
        End If
        For Each member In awaitingCommit
            member.AcknowledgeAtlasPublication(acceptedTimingKey)
        Next
        awaitingCommit.Clear()
        acceptedTimingKey = 0
        RenderBackendStartup.PublishedFrame(RenderBackend.Direct3D12)
    End Sub

    Private Sub RecordCopies(index As Integer)
        Dim recordStarted = D3D_RefreshDiagnostics.Start()
        ReadCompletedCopyTiming(index)
        ReleaseConversions(index)
        descriptors(index).Reset()
        copied.Clear()
        copiedSlots.Clear()
        Dim candidates = copyCandidates(index)
        lastCopyCandidateCountValue = candidates.Count
        For Each slot In candidates
            If slot.SharedRegion OrElse slot.PendingRegions(index).IsEmpty OrElse slot.Presenter.RetainedContent Is Nothing Then Continue For
            If Not layoutNeedsCommit AndAlso Not slot.Presenter.OwnerControl.Visible AndAlso Not pending.Contains(slot.Presenter) Then Continue For
            Dim previous As Long
            If preparedSlots.TryGetValue(slot, previous) AndAlso previous = slot.Revision Then Continue For
            copiedSlots.Add(slot)
        Next
        If copiedSlots.Count = 0 Then
            If preparedSlots.Count = 0 Then pending.Clear()
            preparedOutdated = False
            Return
        End If
        If TryRecordParallelCopies(index) Then
            CompleteCopyRecording(index)
            D3D_RefreshDiagnostics.Record(recordStarted, "Dx12AtlasRecordParallel", Host)
            Return
        End If
        EnsureCopyCommands()
        Dim timeCopy = D3D_FrameTimeline.Log.IsEnabled() AndAlso EnsureCopyTiming()
        allocators(index).Reset()
        D3D12_DrawState.EndList(commands)
        commands.Reset(allocators(index), Nothing)
        Try
            If timeCopy Then copyTiming.BeginSample(commands, index)
            Dim dst = buffers(index)
            commands.ResourceBarrierTransition(dst, ResourceStates.Present, ResourceStates.CopyDest)
            For Each slot In copiedSlots
                Dim dirty = slot.PendingRegions(index)
                Dim source = slot.Presenter.RetainedContent
                Dim destRegion = dirty
                destRegion.Offset(slot.Bounds.Location)
                copied.Add(New Vortice.RawRect(destRegion.Left, destRegion.Top, destRegion.Right, destRegion.Bottom))
                dirty.Offset(slot.Presenter.ViewOffset)
                Dim overlay = slot.Presenter.ViewOverlay
                If source.Description.Format <> activeFormat Then
                    ' SDR content is decoded into the same scRGB atlas when a host contains both kinds of slot.
                    If rtvHeap Is Nothing Then Throw New InvalidOperationException("The atlas format does not support this slot conversion.")
                    commands.ResourceBarrierTransition(dst, ResourceStates.CopyDest, ResourceStates.RenderTarget)
                    Dim rtv = RenderView(rtvHeap, index)
                    commands.ClearRenderTargetView(rtv, New Vortice.Mathematics.Color4(0, 0, 0, 0), {copied.Last()})
                    Dim area As New Vortice.Mathematics.Size(atlasSize.Width, atlasSize.Height)
                    Dim destination = slot.Bounds
                    If slot.Presenter.ViewParent IsNot Nothing Then
                        destination.Offset(-slot.Presenter.ViewOffset.X, -slot.Presenter.ViewOffset.Y)
                        destination.Size = New Size(CInt(source.Description.Width), CInt(source.Description.Height))
                    End If
                    manager.GetImages(True).DrawTexture(commands, conversions(index), rtv, source, destination, area, 1, destRegion, pointSample:=True, descriptorArena:=descriptors(index))
                    If overlay.Ink.A > 0 Then overlay.Draw(manager.GetShapes(True), commands, rtv, area, slot.Bounds, destRegion, 1)
                    commands.ResourceBarrierTransition(dst, ResourceStates.RenderTarget, ResourceStates.CopyDest)
                    Continue For
                End If
                commands.ResourceBarrierTransition(source, ResourceStates.PixelShaderResource, ResourceStates.CopySource)
                Dim sourceRegion As New Vortice.Mathematics.Box(dirty.Left, dirty.Top, 0, dirty.Right, dirty.Bottom, 1)
                commands.CopyTextureRegion(New TextureCopyLocation(dst, 0UI), CUInt(destRegion.X), CUInt(destRegion.Y), 0,
                                           New TextureCopyLocation(source, 0UI), sourceRegion)
                commands.ResourceBarrierTransition(source, ResourceStates.CopySource, ResourceStates.PixelShaderResource)
                If overlay.Ink.A > 0 Then
                    If rtvHeap Is Nothing Then rtvHeap = CreateAtlasViews(buffers)
                    commands.ResourceBarrierTransition(dst, ResourceStates.CopyDest, ResourceStates.RenderTarget)
                    overlay.Draw(manager.GetShapes(), commands, RenderView(rtvHeap, index),
                                 New Vortice.Mathematics.Size(atlasSize.Width, atlasSize.Height), slot.Bounds, destRegion, 1)
                    commands.ResourceBarrierTransition(dst, ResourceStates.RenderTarget, ResourceStates.CopyDest)
                End If
            Next
            commands.ResourceBarrierTransition(dst, ResourceStates.CopyDest, ResourceStates.Present)
            If timeCopy Then copyTiming.EndSample(commands, index)
        Catch
            Try
                D3D12_DrawState.EndList(commands)
                commands.Close()
            Catch ex As Exception
                System.Diagnostics.Trace.TraceWarning("DX12 abandoned atlas copy: {0}", ex.Message)
            End Try
            Throw
        End Try
        D3D12_DrawState.EndList(commands)
        commands.Close()
        fences(index) = manager.Submit(commands)
        If timeCopy Then copySubmittedQpc(index) = Stopwatch.GetTimestamp()
        lastCopyRecorders = 1
        CompleteCopyRecording(index)
        D3D_RefreshDiagnostics.Record(recordStarted, "Dx12AtlasRecordSerial", Host)
    End Sub

    Private Function EnsureCopyTiming() As Boolean
        If copyTimingUnavailable Then Return False
        If copyTiming Is Nothing Then copyTiming = D3D12_TimestampReadback.TryCreate(manager, fences.Length)
        copyTimingUnavailable = copyTiming Is Nothing
        Return Not copyTimingUnavailable
    End Function

    Private Sub ReadCompletedCopyTiming(index As Integer)
        ' RecordCopies is entered only after this buffer's previous submission fence completed.
        Dim submitted = copySubmittedQpc(index)
        copySubmittedQpc(index) = 0
        If submitted = 0 OrElse Not D3D_FrameTimeline.Log.IsEnabled() Then Return
        Dim duration = copyTiming.ReadNanoseconds(index)
        If duration.HasValue Then D3D_FrameTimeline.Log.AtlasGpuCopyDuration(Host.Handle.ToInt64(), duration.Value, submitted)
    End Sub

    Private Function TryRecordParallelCopies(index As Integer) As Boolean
        ' Batch preparation and extra queue submissions are not worthwhile for small updates.
        If Not GlobalOptions.Dx12ParallelAtlasRecordingEnabled OrElse layoutNeedsCommit OrElse
           RenderBackendSwitching.InTransition OrElse copiedSlots.Count < 32 OrElse
           GlobalOptions.RenderWorkerThreadBudget < 2 Then Return False
        Dim packets As New List(Of D3D12_AtlasCopyRecorder.CopyPacket)(copiedSlots.Count)
        Dim sources As New HashSet(Of IntPtr)()
        For Each slot In copiedSlots
            Dim source = slot.Presenter.RetainedContent
            If slot.Presenter.ViewOverlay.Ink.A > 0 OrElse source.Description.Format <> activeFormat OrElse Not sources.Add(source.NativePointer) Then Return False
            Dim dirty = slot.PendingRegions(index)
            Dim dest = dirty
            dest.Offset(slot.Bounds.Location)
            dirty.Offset(slot.Presenter.ViewOffset)
            packets.Add(New D3D12_AtlasCopyRecorder.CopyPacket(source, dirty, dest.Location))
        Next
        If parallelCopies(index) Is Nothing Then parallelCopies(index) = New D3D12_AtlasCopyRecorder(manager.Device)
        Dim recorders = parallelCopies(index)
        Dim count = recorders.TryRecord(buffers(index), packets)
        If count = 0 Then Return False
        For Each packet In packets
            copied.Add(New Vortice.RawRect(packet.Destination.X, packet.Destination.Y,
                                         packet.Destination.X + packet.SourceArea.Width, packet.Destination.Y + packet.SourceArea.Height))
        Next
        fences(index) = recorders.Submit(manager, count)
        lastCopyRecorders = count
        Return True
    End Function

    Private Sub CompleteCopyRecording(index As Integer)
        Dim extending = preparedSlots.Count > 0
        For Each slot In copiedSlots
            preparedSlots(slot) = slot.Revision
        Next
        ' DXGI must receive damage for every copy since the last accepted Present, not only this submission.
        Dim regions As Vortice.RawRect()
        If extending Then
            regions = New Vortice.RawRect(preparedSlots.Count - 1) {}
            Dim i = 0
            For Each slot In preparedSlots.Keys
                Dim area = slot.PendingRegions(index)
                area.Offset(slot.Bounds.Location)
                regions(i) = New Vortice.RawRect(area.Left, area.Top, area.Right, area.Bottom)
                i += 1
            Next
        Else
            regions = copied.ToArray()
        End If
        preparedParameters = New PresentParameters With {.DirtyRectangles = regions}
        preparedIndex = index
        preparedOutdated = False
        CopyProbe?.Invoke(buffers(index), If(extending, copied.ToArray(), regions))
        If D3D_FrameTimeline.Log.IsEnabled() Then D3D_FrameTimeline.Log.AtlasCopy(Host.Handle.ToInt64(), copied.Count, Stopwatch.GetTimestamp())
    End Sub

    Private Sub InvalidatePreparedCopies()
        preparedIndex = -1
        preparedOutdated = False
        preparedSlots.Clear()
    End Sub

    Private Function CreateAtlasViews(targets As ID3D12Resource()) As ID3D12DescriptorHeap
        Dim heap = manager.Device.CreateDescriptorHeap(New DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 2))
        Try
            For i = 0 To 1
                manager.Device.CreateRenderTargetView(targets(i), Nothing, RenderView(heap, i))
            Next
            Return heap
        Catch
            heap.Dispose()
            Throw
        End Try
    End Function

    Private Function RenderView(heap As ID3D12DescriptorHeap, index As Integer) As CpuDescriptorHandle
        Dim handle = heap.GetCPUDescriptorHandleForHeapStart()
        Dim stepBytes = manager.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView)
        handle.Ptr = New UIntPtr(handle.Ptr.ToUInt64() + CULng(index) * stepBytes)
        Return handle
    End Function

    Private Sub ReleaseConversions(index As Integer)
        For Each resource In conversions(index)
            resource.Dispose()
        Next
        conversions(index).Clear()
    End Sub

    Private ReadOnly Property CacheBytes As Long Implements D3D_IRenderCacheOwner.CacheBytes
        Get
            Return atlasBytes
        End Get
    End Property

    Private ReadOnly Property OldestUseTick As Long Implements D3D_IRenderCacheOwner.OldestUseTick
        Get
            Return Long.MaxValue
        End Get
    End Property

    Private Function TrimOldest() As Boolean Implements D3D_IRenderCacheOwner.TrimOldest
        Return False ' Both flip buffers belong to the active compositor working set.
    End Function

    Private Sub ReleaseAllBudgeted() Implements D3D_IRenderCacheOwner.ReleaseAll
        ' ReleaseBackend owns the chain and its attached HWND visuals.
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        If Threading.Interlocked.Exchange(disposed, 1) <> 0 Then Return
        If TypeOf Host Is Form Then RemoveHandler Host.Resize, AddressOf HostResized
        deferredRecordings = Nothing
        deferredLayout = Nothing
        atlasBytes = 0
        Dim retiredComposition = composition
        Dim retiredFactory = factory
        manager.RetireAfterGpu(Sub()
                                   Try
                                       ReleaseGpuResources()
                                   Finally
                                       Try
                                           retiredComposition.Dispose()
                                       Finally
                                           retiredFactory.Dispose()
                                       End Try
                                   End Try
                               End Sub)
    End Sub

    Private Sub ReleaseGpuResources()
        commands?.Dispose()
        copyTiming?.Dispose()
        ReleaseChainBuffers()
        For i = 0 To 1
            parallelCopies(i)?.Dispose()
            descriptors(i).Dispose()
            allocators(i)?.Dispose()
        Next
        chain?.Dispose()
    End Sub
End Class
