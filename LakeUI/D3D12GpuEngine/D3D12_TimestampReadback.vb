Imports SharpGen.Runtime
Imports Vortice.Direct3D12

' The owner must fence each slot before reusing or reading it, and retire after GPU use.
Friend NotInheritable Class D3D12_TimestampReadback
    Implements IDisposable

    Private ReadOnly queries As ID3D12QueryHeap
    Private ReadOnly readback As ID3D12Resource
    Private ReadOnly frequency As ULong

    Private Sub New(queries As ID3D12QueryHeap, readback As ID3D12Resource, frequency As ULong)
        Me.queries = queries
        Me.readback = readback
        Me.frequency = frequency
    End Sub

    Friend Shared Function TryCreate(manager As D3D12_DeviceManager, slots As Integer) As D3D12_TimestampReadback
        Dim queries As ID3D12QueryHeap = Nothing
        Dim readback As ID3D12Resource = Nothing
        Try
            Dim frequency As ULong
            If Not manager.DirectQueue.GetTimestampFrequency(frequency).Success OrElse frequency = 0UL Then Return Nothing
            queries = manager.Device.CreateQueryHeap(Of ID3D12QueryHeap)(New QueryHeapDescription(QueryHeapType.Timestamp, CUInt(slots * 2)))
            readback = manager.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(CULng(slots * 16)), ResourceStates.CopyDest)
            Return New D3D12_TimestampReadback(queries, readback, frequency)
        Catch ex As SharpGenException
            readback?.Dispose()
            queries?.Dispose()
            Return Nothing
        End Try
    End Function

    Friend Sub BeginSample(commands As ID3D12GraphicsCommandList, slot As Integer)
        commands.EndQuery(queries, QueryType.Timestamp, CUInt(slot * 2))
    End Sub

    Friend Sub EndSample(commands As ID3D12GraphicsCommandList, slot As Integer)
        Dim first = CUInt(slot * 2)
        commands.EndQuery(queries, QueryType.Timestamp, first + 1UI)
        commands.ResolveQueryData(queries, QueryType.Timestamp, first, 2UI, readback, CULng(slot * 16))
    End Sub

    Friend Function ReadNanoseconds(slot As Integer, Optional ByRef gpuStart As ULong = 0UL) As Long?
        gpuStart = 0UL
        Try
            Dim offset = slot * 2
            Dim values = readback.Map(Of ULong)(0, offset + 2)
            Try
                Dim first = values(offset)
                Dim last = values(offset + 1)
                If first = 0UL OrElse last < first Then Return Nothing
                Dim duration = (last - first) * (1000000000.0R / frequency)
                If duration >= CDbl(Long.MaxValue) Then Return Nothing
                gpuStart = first
                Return CLng(duration)
            Finally
                readback.Unmap(0)
            End Try
        Catch ex As SharpGenException
            Return Nothing
        End Try
    End Function

    Friend Function EstimateStartQpc(gpuStart As ULong, calibrationGpu As ULong, calibrationQpc As ULong) As Long?
        ' Subtract in the GPU clock domain before converting to avoid losing low bits.
        Dim delta = If(gpuStart >= calibrationGpu, CDbl(gpuStart - calibrationGpu), -CDbl(calibrationGpu - gpuStart))
        If Math.Abs(delta) > CDbl(frequency) * 2 Then Return Nothing
        Dim estimate = CDbl(calibrationQpc) + delta * (CDbl(Stopwatch.Frequency) / frequency)
        If estimate <= 0 OrElse estimate >= CDbl(Long.MaxValue) Then Return Nothing
        Return CLng(estimate)
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        readback.Dispose()
        queries.Dispose()
    End Sub
End Class
