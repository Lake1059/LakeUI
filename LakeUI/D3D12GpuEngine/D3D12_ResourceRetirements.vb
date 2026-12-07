Imports System.Threading.Tasks
Imports Vortice.Direct3D12

' One reader per device generation. Held references outlive the rendering owner.
Friend NotInheritable Class D3D12_ResourceRetirements
    Private ReadOnly gate As New Object()
    Private ReadOnly pending As New Queue(Of (FenceValue As ULong, Release As Action))()
    Private ReadOnly device As ID3D12Device
    Private ReadOnly directQueue As ID3D12CommandQueue
    Private ReadOnly fence As ID3D12Fence
    Private worker As Task
    Private closed As Boolean

    Friend Sub New(device As ID3D12Device, directQueue As ID3D12CommandQueue, fence As ID3D12Fence)
        Me.device = device.QueryInterface(Of ID3D12Device)()
        Try
            Me.directQueue = directQueue.QueryInterface(Of ID3D12CommandQueue)()
            Me.fence = fence.QueryInterface(Of ID3D12Fence)()
        Catch
            Me.directQueue?.Dispose()
            Me.device.Dispose()
            Throw
        End Try
    End Sub

    Friend Sub Enqueue(fenceValue As ULong, release As Action)
        SyncLock gate
            ObjectDisposedException.ThrowIf(closed, Me)
            pending.Enqueue((fenceValue, release))
            If worker Is Nothing Then worker = Task.Run(AddressOf DrainAsync)
        End SyncLock
    End Sub

    Friend Sub Close()
        SyncLock gate
            If closed Then Return
            closed = True
            If worker Is Nothing Then ReleaseReferences()
        End SyncLock
    End Sub

    Private Async Function DrainAsync() As Task
        Dim ready As New List(Of Action)()
        While True
            SyncLock gate
                If pending.Count = 0 Then
                    worker = Nothing
                    If closed Then ReleaseReferences()
                    Return
                End If
                Dim completed = fence.CompletedValue
                If pending.Peek().FenceValue > completed AndAlso device.DeviceRemovedReason.Failure Then completed = ULong.MaxValue
                While pending.Count > 0 AndAlso pending.Peek().FenceValue <= completed
                    ready.Add(pending.Dequeue().Release)
                End While
            End SyncLock
            If ready.Count = 0 Then
                Await Task.Delay(25).ConfigureAwait(False)
            Else
                For Each release In ready
                    Try
                        release()
                    Catch ex As Exception
                        Trace.TraceWarning("DX12 abandoned resource retirement: {0}", ex.Message)
                    End Try
                Next
                ready.Clear()
            End If
        End While
    End Function

    Private Sub ReleaseReferences()
        fence.Dispose()
        directQueue.Dispose()
        device.Dispose()
    End Sub
End Class
