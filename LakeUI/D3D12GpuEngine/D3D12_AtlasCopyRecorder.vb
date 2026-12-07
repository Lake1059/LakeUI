Imports System.Threading.Tasks
Imports Vortice.Direct3D12

' One instance per flip buffer. The atlas owner joins recording and checks its fence before reuse.
Friend NotInheritable Class D3D12_AtlasCopyRecorder
    Implements IDisposable

    Friend Structure CopyPacket
        Friend ReadOnly Source As ID3D12Resource
        Friend ReadOnly SourceArea As Rectangle
        Friend ReadOnly Destination As Point

        Friend Sub New(source As ID3D12Resource, area As Rectangle, destination As Point)
            Me.Source = source
            SourceArea = area
            Me.Destination = destination
        End Sub
    End Structure

    Private NotInheritable Class Recorder
        Implements IDisposable

        Private ReadOnly allocator As ID3D12CommandAllocator
        Friend ReadOnly List As ID3D12GraphicsCommandList

        Friend Sub New(device As ID3D12Device)
            allocator = device.CreateCommandAllocator(CommandListType.Direct)
            Try
                List = device.CreateCommandList(Of ID3D12GraphicsCommandList)(0, CommandListType.Direct, allocator, Nothing)
                List.Close()
            Catch
                List?.Dispose()
                allocator.Dispose()
                Throw
            End Try
        End Sub

        Friend Sub Record(write As Action(Of ID3D12GraphicsCommandList))
            allocator.Reset()
            List.Reset(allocator, Nothing)
            Try
                write(List)
            Finally
                List.Close()
            End Try
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            List.Dispose()
            allocator.Dispose()
        End Sub
    End Class

    Private ReadOnly device As ID3D12Device
    Private ReadOnly parts(3) As Recorder
    Private before As Recorder
    Private after As Recorder
    Private beforeList As ID3D12CommandList()
    Private afterList As ID3D12CommandList()
    Private ReadOnly lists(3)() As ID3D12CommandList

    Friend Sub New(device As ID3D12Device)
        Me.device = device
    End Sub

    Friend Function TryRecord(destination As ID3D12Resource, packets As IReadOnlyList(Of CopyPacket)) As Integer
        Dim count = Math.Min(parts.Length, Math.Min(GlobalOptions.RenderWorkerThreadBudget, packets.Count \ 16))
        If count < 2 Then Return 0
        For i = 0 To count - 1
            If parts(i) Is Nothing Then parts(i) = New Recorder(device)
        Next
        If before Is Nothing Then
            before = New Recorder(device)
            beforeList = {before.List}
        End If
        If after Is Nothing Then
            after = New Recorder(device)
            afterList = {after.List}
        End If
        Dim tasks(count - 1) As Task(Of Boolean)
        Dim first = StartPart(1, count, destination, packets)
        If first Is Nothing Then Return 0
        tasks(1) = first
        Try
            For i = 2 To count - 1
                tasks(i) = StartPart(i, count, destination, packets)
            Next
            before.Record(Sub(list) list.ResourceBarrierTransition(destination, ResourceStates.Present, ResourceStates.CopyDest))
            RecordPart(0, count, destination, packets)
            For i = 2 To count - 1
                If tasks(i) Is Nothing Then RecordPart(i, count, destination, packets)
            Next
            after.Record(Sub(list) list.ResourceBarrierTransition(destination, ResourceStates.CopyDest, ResourceStates.Present))
        Finally
            ' Observe every worker even when CPU recording fails; its resources are borrowed from the UI owner.
            Task.WhenAll(tasks.Where(Function(task) task IsNot Nothing)).GetAwaiter().GetResult()
        End Try
        Return count
    End Function

    Private Function StartPart(index As Integer, count As Integer, destination As ID3D12Resource,
                               packets As IReadOnlyList(Of CopyPacket)) As Task(Of Boolean)
        Return D3D_BackgroundWork.TryRun(Function()
                                              RecordPart(index, count, destination, packets)
                                              Return True
                                          End Function)
    End Function

    Private Sub RecordPart(index As Integer, count As Integer, destination As ID3D12Resource, packets As IReadOnlyList(Of CopyPacket))
        Dim start = index * packets.Count \ count
        Dim finish = (index + 1) * packets.Count \ count
        parts(index).Record(Sub(list)
                                Dim target As New TextureCopyLocation(destination, 0UI)
                                For i = start To finish - 1
                                    Dim item = packets(i)
                                    Dim area = item.SourceArea
                                    list.ResourceBarrierTransition(item.Source, ResourceStates.PixelShaderResource, ResourceStates.CopySource)
                                    Dim region As New Vortice.Mathematics.Box(area.Left, area.Top, 0, area.Right, area.Bottom, 1)
                                    list.CopyTextureRegion(target, CUInt(item.Destination.X), CUInt(item.Destination.Y), 0,
                                                           New TextureCopyLocation(item.Source, 0UI), region)
                                    list.ResourceBarrierTransition(item.Source, ResourceStates.CopySource, ResourceStates.PixelShaderResource)
                                Next
                            End Sub)
    End Sub

    Friend Function Submit(manager As D3D12_DeviceManager, count As Integer) As Long
        Dim group = lists(count - 1)
        If group Is Nothing Then
            group = New ID3D12CommandList(count - 1) {}
            For i = 0 To count - 1
                group(i) = parts(i).List
            Next
            lists(count - 1) = group
        End If
        Return manager.SubmitAtlasCopies(beforeList, group, afterList)
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        For Each part In parts
            part?.Dispose()
        Next
        before?.Dispose()
        after?.Dispose()
    End Sub
End Class
