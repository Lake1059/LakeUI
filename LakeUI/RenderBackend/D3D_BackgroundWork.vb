Imports System.Runtime.InteropServices
Imports System.Threading
Imports System.Threading.Tasks

Friend Module D3D_BackgroundWork
    Private ReadOnly gate As New Object()
    Private ReadOnly physical As New Lazy(Of Integer)(AddressOf CountPhysicalCores)
    Private active As Integer
    Private ReadOnly waiters As New LinkedList(Of TaskCompletionSource)()

    Friend ReadOnly Property PhysicalCores As Integer
        Get
            Return physical.Value
        End Get
    End Property

    Friend ReadOnly Property ActiveCount As Integer
        Get
            SyncLock gate
                Return active
            End SyncLock
        End Get
    End Property

    Friend Sub BudgetChanged()
        SyncLock gate
            AdmitWaiters()
        End SyncLock
    End Sub

    Friend Async Function RunAsync(Of T)(work As Func(Of T), cancellation As CancellationToken) As Task(Of T)
        cancellation.ThrowIfCancellationRequested()
        Dim waiter As LinkedListNode(Of TaskCompletionSource) = Nothing
        SyncLock gate
            If waiters.Count = 0 AndAlso active < GlobalOptions.RenderWorkerThreadBudget Then
                active += 1
            Else
                waiter = waiters.AddLast(New TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            End If
        End SyncLock
        If waiter IsNot Nothing Then
            Try
                Await waiter.Value.Task.WaitAsync(cancellation).ConfigureAwait(False)
            Catch ex As OperationCanceledException
                SyncLock gate
                    ' Cancellation may win the async wait after AdmitWaiters reserved this slot.
                    If waiter.List Is Nothing Then
                        active -= 1
                    Else
                        waiters.Remove(waiter)
                    End If
                    AdmitWaiters()
                End SyncLock
                Throw
            End Try
        End If
        Return Await RunReservedAsync(work, cancellation).ConfigureAwait(False)
    End Function

    ' Speculative work never queues behind a saturated budget.
    Friend Function TryRun(Of T)(work As Func(Of T), Optional cancellation As CancellationToken = Nothing) As Task(Of T)
        SyncLock gate
            If cancellation.IsCancellationRequested OrElse waiters.Count > 0 OrElse active >= GlobalOptions.RenderWorkerThreadBudget Then Return Nothing
            active += 1
        End SyncLock
        If cancellation.CanBeCanceled Then Return RunReservedAsync(work, cancellation)
        Return Task.Run(Function()
                            Try
                                Return work()
                            Finally
                                Release()
                            End Try
                        End Function)
    End Function

    Private Async Function RunReservedAsync(Of T)(work As Func(Of T), cancellation As CancellationToken) As Task(Of T)
        Try
            Return Await Task.Run(work, cancellation).ConfigureAwait(False)
        Finally
            ' Also runs when cancellation prevents the worker delegate from starting.
            Release()
        End Try
    End Function

    Private Sub Release()
        SyncLock gate
            active -= 1
            AdmitWaiters()
        End SyncLock
    End Sub

    Private Sub AdmitWaiters()
        Dim budget = GlobalOptions.RenderWorkerThreadBudget
        While active < budget AndAlso waiters.First IsNot Nothing
            Dim ready = waiters.First.Value
            waiters.RemoveFirst()
            active += 1
            ready.SetResult()
        End While
    End Sub

    <DllImport("kernel32.dll", SetLastError:=True)>
    Private Function GetLogicalProcessorInformationEx(relationship As Integer, buffer As IntPtr, ByRef length As UInteger) As <MarshalAs(UnmanagedType.Bool)> Boolean
    End Function

    Private Function CountPhysicalCores() As Integer
        Const relationProcessorCore As Integer = 0
        Dim bytes As UInteger
        GetLogicalProcessorInformationEx(relationProcessorCore, IntPtr.Zero, bytes)
        For attempt = 1 To 3
            If bytes < 8 OrElse bytes > 1024 * 1024 Then Exit For
            Dim buffer = Marshal.AllocHGlobal(CInt(bytes))
            Try
                If Not GetLogicalProcessorInformationEx(relationProcessorCore, buffer, bytes) Then Continue For
                Dim count = 0
                Dim offset = 0
                While offset <= CInt(bytes) - 8
                    Dim size = Marshal.ReadInt32(buffer, offset + 4)
                    If size < 8 OrElse size > CInt(bytes) - offset Then Return 1
                    If Marshal.ReadInt32(buffer, offset) = relationProcessorCore Then count += 1
                    offset += size
                End While
                If offset = CInt(bytes) AndAlso count > 0 Then Return count
            Finally
                Marshal.FreeHGlobal(buffer)
            End Try
        Next
        ' A logical processor count is not a safe fallback on SMT hardware.
        Return 1
    End Function
End Module
