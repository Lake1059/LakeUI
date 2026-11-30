Imports SharpGen.Runtime
Imports Vortice.Direct3D12
Imports Vortice.DirectComposition
Imports Vortice.DXGI

' All child HWNDs of one host sample independent rectangles in one flip chain.
Friend NotInheritable Class D3D12_WindowAtlas
    Implements IDisposable, D3D_IRenderCacheOwner

    Private NotInheritable Class Slot
        Public Presenter As D3D12_CompositionPresenter
        Public Target As IDCompositionTarget
        Public Visual As IDCompositionVisual
        Public PendingRegions(1) As Rectangle
        Public Bounds As Rectangle
        Public NeedsBinding As Boolean = True
    End Class

    Private ReadOnly manager As D3D12_DeviceManager
    Private ReadOnly composition As IDCompositionDevice
    Private ReadOnly factory As IDXGIFactory2
    Private ReadOnly slots As New Dictionary(Of D3D12_CompositionPresenter, Slot)()
    Private ReadOnly pending As New HashSet(Of D3D12_CompositionPresenter)()
    Private ReadOnly awaitingCommit As New HashSet(Of D3D12_CompositionPresenter)()
    Private chain As IDXGISwapChain3
    Private layoutNeedsCommit As Boolean
    Private preparedIndex As Integer = -1
    Private ReadOnly copied As New List(Of Vortice.RawRect)()
    Private preparedParameters As PresentParameters
    Private ReadOnly copiedSlots As New List(Of Slot)()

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
        Return If(slots.Keys.Any(Function(presenter) presenter.FloatOutput AndAlso presenter.OwnerControl.Visible), Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm)
    End Function

    Private allocators(1) As ID3D12CommandAllocator
    Private buffers(1) As ID3D12Resource
    Private fences(1) As Long
    Private commands As ID3D12GraphicsCommandList
    Private layoutDirty As Boolean = True
    Friend ReadOnly Property Count As Integer
        Get
            Return slots.Count
        End Get
    End Property

    Friend ReadOnly Property Host As Control

    Friend Function HasPublicationFor(presenter As D3D12_CompositionPresenter) As Boolean
        Return pending.Contains(presenter) OrElse awaitingCommit.Contains(presenter)
    End Function

    Friend Sub New(manager As D3D12_DeviceManager, host As Control)
        Me.manager = manager
        Me.Host = host
        factory = Global.Vortice.DXGI.DXGI.CreateDXGIFactory2(Of IDXGIFactory2)(False)
        composition = DComp.DCompositionCreateDevice2(Of IDCompositionDevice)(Nothing)
        D3D_GpuCache.Register(Me)
    End Sub

    Friend Sub Attach(presenter As D3D12_CompositionPresenter)
        Dim slot As New Slot With {.Presenter = presenter}
        Try
            composition.CreateTargetForHwnd(presenter.WindowHandle, False, slot.Target).CheckError()
            composition.CreateVisual(slot.Visual).CheckError()
            slot.Target.SetRoot(slot.Visual).CheckError()
            slots.Add(presenter, slot)
            layoutDirty = True
        Catch
            slot.Visual?.Dispose()
            slot.Target?.Dispose()
            Throw
        End Try
    End Sub

    Friend Sub Detach(presenter As D3D12_CompositionPresenter)
        Dim slot As Slot = Nothing
        If Not slots.Remove(presenter, slot) Then Return
        pending.Remove(presenter)
        awaitingCommit.Remove(presenter)
        preparedIndex = -1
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

    Friend Sub Stage(presenter As D3D12_CompositionPresenter, region As Rectangle)
        Dim slot = slots(presenter)
        If slot.Bounds.Size <> presenter.OwnerControl.ClientSize Then layoutDirty = True
        For index = 0 To 1
            Dim previous = slot.PendingRegions(index)
            slot.PendingRegions(index) = If(previous.IsEmpty, region, Rectangle.Union(previous, region))
        Next
        pending.Add(presenter)
        preparedIndex = -1
        D3D12StartupDispatch.QueueAtlas(Me)
    End Sub

    Private Sub Arrange()
        Dim ordered = slots.Values.ToArray()
        Dim sizes = Array.ConvertAll(ordered, Function(slot) New Size(slot.Presenter.BufferSize.Width, slot.Presenter.BufferSize.Height))
        Dim bounds As Rectangle() = Nothing
        Dim nextSize = PackSlots(sizes, bounds)
        Dim requested = RequestedFormat()
        nextSize = ChooseBufferSize(nextSize, If(requested = Format.R16G16B16A16_Float, 8, 4))
        Dim rebuild = nextSize <> atlasSize OrElse requested <> activeFormat OrElse chain Is Nothing
        If rebuild Then RebuildChain(nextSize, requested)
        For i = 0 To ordered.Length - 1
            Dim slot = ordered(i)
            Dim r = bounds(i)
            If Not slot.NeedsBinding AndAlso slot.Bounds = r Then Continue For
            If slot.NeedsBinding Then slot.Visual.SetContent(chain).CheckError()
            slot.Visual.SetClip(New Vortice.RawRectF(r.Left, r.Top, r.Right, r.Bottom)).CheckError()
            slot.Visual.SetOffsetX(CSng(-r.Left)).CheckError()
            slot.Visual.SetOffsetY(CSng(-r.Top)).CheckError()
            slot.Bounds = r
            slot.NeedsBinding = False
            Array.Fill(slot.PendingRegions, New Rectangle(Point.Empty, r.Size))
            If slot.Presenter.RetainedContent IsNot Nothing Then pending.Add(slot.Presenter)
            layoutNeedsCommit = True
        Next
        layoutDirty = False
        preparedIndex = -1
    End Sub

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
            If format = Format.R16G16B16A16_Float Then
                nextHeap = manager.Device.CreateDescriptorHeap(New DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 2))
                For i = 0 To 1
                    manager.Device.CreateRenderTargetView(nextBuffers(i), Nothing, RenderView(nextHeap, i))
                Next
            End If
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
        buffers = nextBuffers
        rtvHeap = nextHeap
        activeFormat = format
        atlasSize = size
        atlasBytes = manager.GetAllocationBytes(nextBuffers(0)) * nextBuffers.Length
        For Each slot In slots.Values
            slot.NeedsBinding = True
        Next
        ' The visuals keep displaying the previous chain until the new frame is committed.
        If oldChain IsNot Nothing Then manager.RetireAfterGpu(Sub()
                                                                oldHeap?.Dispose()
                                                                For Each buffer In oldBuffers
                                                                    buffer?.Dispose()
                                                                Next
                                                                oldChain.Dispose()
                                                            End Sub)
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
        If Not manager.WaitForFence(fences.Max(), D3D12_DeviceManager.FrameWait) Then Return False
        pending.UnionWith(awaitingCommit)
        awaitingCommit.Clear()
        layoutDirty = True
        layoutNeedsCommit = False
        preparedIndex = -1
        ReleaseChainBuffers()
        chain?.Dispose()
        chain = Nothing
        atlasSize = Size.Empty
        atlasBytes = 0
        Return True
    End Function

    Friend Function Flush() As Boolean
        FinishCompositionCommit()
        If pending.Count = 0 Then Return True
        If RequestedFormat() <> activeFormat Then layoutDirty = True
        If layoutDirty Then Arrange()
        Dim index = CInt(chain.CurrentBackBufferIndex)
        If index <> preparedIndex Then
            If Not manager.WaitForFence(fences(index), D3D12_DeviceManager.FrameWait) Then Return False
            RecordCopies(index)
            If copied.Count = 0 Then Return True
        End If

        Dim flags = PresentFlags.DoNotWait
        Dim result As Result
        If layoutNeedsCommit Then
            result = chain.Present(0, flags)
        Else
            result = chain.Present1(0, flags, preparedParameters)
        End If
        If result.Code = &H887A000A Then Return False ' DXGI_ERROR_WAS_STILL_DRAWING
        result.CheckError()
        If result.Code <> 0 Then Return False ' Status, e.g. occluded or changing display mode.
        ' Only an accepted Present consumes buffer damage and logical publication.
        For Each slot In copiedSlots
            slot.PendingRegions(index) = Rectangle.Empty
        Next
        preparedIndex = -1
        awaitingCommit.UnionWith(pending)
        pending.Clear()
        FinishCompositionCommit()
        Return True
    End Function

    Private Sub FinishCompositionCommit()
        If awaitingCommit.Count = 0 Then Return
        If layoutNeedsCommit Then
            composition.Commit().CheckError()
            layoutNeedsCommit = False
        End If
        For Each member In awaitingCommit
            member.AcknowledgeAtlasPublication()
        Next
        awaitingCommit.Clear()
        RenderBackendStartup.PublishedFrame(RenderBackend.Direct3D12)
    End Sub

    Private Sub RecordCopies(index As Integer)
        ReleaseConversions(index)
        descriptors(index).Reset()
        copied.Clear()
        copiedSlots.Clear()
        For Each slot In slots.Values
            If slot.PendingRegions(index).IsEmpty OrElse slot.Presenter.RetainedContent Is Nothing Then Continue For
            If Not layoutNeedsCommit AndAlso Not slot.Presenter.OwnerControl.Visible AndAlso Not pending.Contains(slot.Presenter) Then Continue For
            copiedSlots.Add(slot)
        Next
        If copiedSlots.Count = 0 Then
            pending.Clear()
            Return
        End If
        EnsureCopyCommands()
        allocators(index).Reset()
        D3D12_DrawState.EndList(commands)
        commands.Reset(allocators(index), Nothing)
        Try
            Dim dst = buffers(index)
            commands.ResourceBarrierTransition(dst, ResourceStates.Present, ResourceStates.CopyDest)
            For Each slot In copiedSlots
                Dim dirty = slot.PendingRegions(index)
                Dim source = slot.Presenter.RetainedContent
                Dim destRegion = dirty
                destRegion.Offset(slot.Bounds.Location)
                copied.Add(New Vortice.RawRect(destRegion.Left, destRegion.Top, destRegion.Right, destRegion.Bottom))
                If source.Description.Format <> activeFormat Then
                    ' SDR content is decoded into the same scRGB atlas when a host contains both kinds of slot.
                    If rtvHeap Is Nothing Then Throw New InvalidOperationException("The atlas format does not support this slot conversion.")
                    commands.ResourceBarrierTransition(dst, ResourceStates.CopyDest, ResourceStates.RenderTarget)
                    Dim rtv = RenderView(rtvHeap, index)
                    commands.ClearRenderTargetView(rtv, New Vortice.Mathematics.Color4(0, 0, 0, 0), {copied.Last()})
                    Dim area As New Vortice.Mathematics.Size(atlasSize.Width, atlasSize.Height)
                    manager.GetImages(True).DrawTexture(commands, conversions(index), rtv, source, slot.Bounds, area, 1, destRegion, pointSample:=True, descriptorArena:=descriptors(index))
                    commands.ResourceBarrierTransition(dst, ResourceStates.RenderTarget, ResourceStates.CopyDest)
                    Continue For
                End If
                commands.ResourceBarrierTransition(source, ResourceStates.PixelShaderResource, ResourceStates.CopySource)
                Dim sourceRegion As New Vortice.Mathematics.Box(dirty.Left, dirty.Top, 0, dirty.Right, dirty.Bottom, 1)
                commands.CopyTextureRegion(New TextureCopyLocation(dst, 0UI), CUInt(destRegion.X), CUInt(destRegion.Y), 0,
                                           New TextureCopyLocation(source, 0UI), sourceRegion)
                commands.ResourceBarrierTransition(source, ResourceStates.CopySource, ResourceStates.PixelShaderResource)
            Next
            commands.ResourceBarrierTransition(dst, ResourceStates.CopyDest, ResourceStates.Present)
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
        preparedParameters = New PresentParameters With {.DirtyRectangles = copied.ToArray()}
        preparedIndex = index
    End Sub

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
        atlasBytes = 0
        manager.RetireAfterGpu(AddressOf ReleaseGpuResources)
        composition.Dispose()
        factory.Dispose()
    End Sub

    Private Sub ReleaseGpuResources()
        commands?.Dispose()
        ReleaseChainBuffers()
        For i = 0 To 1
            descriptors(i).Dispose()
            allocators(i)?.Dispose()
        Next
        chain?.Dispose()
    End Sub
End Class
