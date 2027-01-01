Imports System.Threading
Imports System.Threading.Tasks
Imports Vortice.Direct3D12

' One reader per device generation. Held references outlive the rendering owner.
Friend NotInheritable Class D3D12_ResourceRetirements
    Private ReadOnly gate As New Object()
    Private ReadOnly pending As New Queue(Of (FenceValue As ULong, Release As Action))()
    Private ReadOnly device As ID3D12Device
    Private ReadOnly directQueue As ID3D12CommandQueue
    Private ReadOnly fence As ID3D12Fence
    Private ReadOnly wake As New SemaphoreSlim(0)
    Private worker As Task
    Private closed As Boolean
    Private referencesReleased As Boolean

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
            If worker Is Nothing Then
                worker = Task.Run(AddressOf DrainAsync)
            ElseIf wake.CurrentCount = 0 Then
                wake.Release()
            End If
        End SyncLock
    End Sub

    Friend Sub Close()
        Dim releaseReferencesNow = False
        SyncLock gate
            If closed Then Return
            closed = True
            If worker Is Nothing Then
                referencesReleased = True
                releaseReferencesNow = True
            ElseIf wake.CurrentCount = 0 Then
                wake.Release()
            End If
        End SyncLock
        If releaseReferencesNow Then ThreadPool.UnsafeQueueUserWorkItem(AddressOf ReleaseReferencesCallback, Nothing)
    End Sub

    Private Sub ReleaseReferencesCallback(state As Object)
        Try
            ReleaseReferences()
        Catch ex As Exception
            Trace.TraceWarning("DX12 retirement reference release: {0}", ex.Message)
        End Try
    End Sub

    Private Async Function DrainAsync() As Task
        Dim ready As New List(Of Action)()
        Dim releaseReferencesOnExit = False
        While True
            Dim exiting = False
            SyncLock gate
                If pending.Count = 0 Then
                    worker = Nothing
                    If closed AndAlso Not referencesReleased Then
                        referencesReleased = True
                        releaseReferencesOnExit = True
                    End If
                    exiting = True
                Else
                    Dim completed = fence.CompletedValue
                    If pending.Peek().FenceValue > completed AndAlso device.DeviceRemovedReason.Failure Then completed = ULong.MaxValue
                    While pending.Count > 0 AndAlso pending.Peek().FenceValue <= completed
                        ready.Add(pending.Dequeue().Release)
                    End While
                End If
            End SyncLock
            If exiting Then Exit While
            If ready.Count = 0 Then
                Await wake.WaitAsync(25).ConfigureAwait(False)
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
        If releaseReferencesOnExit Then
            Try
                ReleaseReferences()
            Catch ex As Exception
                Trace.TraceWarning("DX12 retirement reference release: {0}", ex.Message)
            End Try
        End If
    End Function

    Private Sub ReleaseReferences()
        ReleaseReference(wake)
        ReleaseReference(fence)
        ReleaseReference(directQueue)
        ReleaseReference(device)
    End Sub

    Private Shared Sub ReleaseReference(resource As IDisposable)
        If resource Is Nothing Then Return
        Try
            resource.Dispose()
        Catch ex As Exception
            Trace.TraceWarning("DX12 retirement reference release: {0}", ex.Message)
        End Try
    End Sub
End Class
