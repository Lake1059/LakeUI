Imports Vortice.Direct3D
Imports Vortice.Direct3D12
Imports Vortice.Mathematics

' One state cache for the current recording on this UI thread. Reset on every list reset.
Friend NotInheritable Class D3D12_DrawState
    <ThreadStatic>
    Private Shared current As D3D12_DrawState
    Private commands As ID3D12GraphicsCommandList
    Private root As ID3D12RootSignature
    Private pipeline As ID3D12PipelineState
    Private heap As ID3D12DescriptorHeap
    Private descriptor As ULong
    Private topology As PrimitiveTopology
    Private viewportWidth, viewportHeight As Integer
    Private clip As Rectangle
    Private target As UIntPtr
    Private vertex As VertexBufferView
    Private vertexSet As Boolean
    Private ReadOnly vertexViews(0) As VertexBufferView
    Friend ReadOnly ShapeConstants(35) As Single
    Friend ReadOnly ImageConstants(31) As Single

    Friend Shared Function ForList(list As ID3D12GraphicsCommandList) As D3D12_DrawState
        If current Is Nothing Then current = New D3D12_DrawState()
        If current.commands IsNot list Then current.Reset(list)
        Return current
    End Function

    Friend Shared Sub EndList(list As ID3D12GraphicsCommandList)
        If current?.commands Is list Then current.Reset(Nothing)
    End Sub

    Private Sub Reset(list As ID3D12GraphicsCommandList)
        commands = list
        root = Nothing
        pipeline = Nothing
        heap = Nothing
        descriptor = 0
        topology = PrimitiveTopology.Undefined
        viewportWidth = 0
        viewportHeight = 0
        clip = Rectangle.Empty
        target = UIntPtr.Zero
        vertexSet = False
    End Sub

    Friend Sub Bind(signature As ID3D12RootSignature, state As ID3D12PipelineState, topology As PrimitiveTopology,
                    width As Integer, height As Integer, scissor As Rectangle, rtv As CpuDescriptorHandle)
        If root IsNot signature Then
            commands.SetGraphicsRootSignature(signature)
            root = signature
            descriptor = 0
        End If
        If pipeline IsNot state Then
            commands.SetPipelineState(state)
            pipeline = state
        End If
        If viewportWidth <> width OrElse viewportHeight <> height Then
            commands.RSSetViewport(New Viewport(0, 0, width, height, 0, 1))
            viewportWidth = width
            viewportHeight = height
        End If
        If clip <> scissor Then
            commands.RSSetScissorRect(New Vortice.RawRect(scissor.Left, scissor.Top, scissor.Right, scissor.Bottom))
            clip = scissor
        End If
        If target <> rtv.Ptr Then
            commands.OMSetRenderTargets(rtv, Nothing)
            target = rtv.Ptr
        End If
        If Me.topology <> topology Then
            commands.IASetPrimitiveTopology(topology)
            Me.topology = topology
        End If
    End Sub

    Friend Sub BindTexture(heap As ID3D12DescriptorHeap, handle As GpuDescriptorHandle)
        If Me.heap IsNot heap Then
            commands.SetDescriptorHeaps(heap)
            Me.heap = heap
            descriptor = 0
        End If
        If descriptor <> handle.Ptr Then
            commands.SetGraphicsRootDescriptorTable(1, handle)
            descriptor = handle.Ptr
        End If
    End Sub

    Friend Sub BindVertices(view As VertexBufferView)
        If vertexSet AndAlso vertex.BufferLocation = view.BufferLocation AndAlso
           vertex.SizeInBytes = view.SizeInBytes AndAlso vertex.StrideInBytes = view.StrideInBytes Then Return
        vertexViews(0) = view
        commands.IASetVertexBuffers(0, vertexViews)
        vertex = view
        vertexSet = True
    End Sub
End Class
