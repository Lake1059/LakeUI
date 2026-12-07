Imports System.Threading
Imports System.Threading.Tasks

Friend Module D3D_ScrollPreparationBudget
    Private Const MaxBytes As Long = 8L * 1024 * 1024
    Private _reserved As Long

    Friend ReadOnly Property ReservedBytes As Long
        Get
            Return Interlocked.Read(_reserved)
        End Get
    End Property

    Friend Function TryStart(Of T)(bytes As Integer, work As Func(Of CancellationToken, T), resultBytes As Func(Of T, Integer), token As CancellationToken) As Entry(Of T)
        Dim current As Long
        Do
            current = ReservedBytes
            Dim limit = Math.Min(MaxBytes, GlobalOptions.CpuCacheBudgetBytes \ 4)
            If bytes <= 0 OrElse bytes > limit - current Then Return Nothing
        Loop Until Interlocked.CompareExchange(_reserved, current + bytes, current) = current

        Dim task As Task(Of T)
        Dim stopSource As CancellationTokenSource = Nothing
        Try
            stopSource = If(token.CanBeCanceled, CancellationTokenSource.CreateLinkedTokenSource(token), New CancellationTokenSource())
            Dim workToken = stopSource.Token
            task = D3D_BackgroundWork.TryRun(Function() work(workToken), workToken)
        Catch
            stopSource?.Dispose()
            Interlocked.Add(_reserved, -bytes)
            Throw
        End Try
        If task Is Nothing Then
            stopSource.Dispose()
            Interlocked.Add(_reserved, -bytes)
            Return Nothing
        End If
        Return New Entry(Of T)(task, bytes, resultBytes, stopSource)
    End Function

    Friend NotInheritable Class Entry(Of T)
        Implements IDisposable

        Private ReadOnly _gate As New Object()
        Private ReadOnly _stopSource As CancellationTokenSource
        Private _bytes As Integer
        Private _finished, _released As Boolean
        Friend ReadOnly Work As Task(Of T)

        Friend Sub New(task As Task(Of T), bytes As Integer, resultBytes As Func(Of T, Integer), stopSource As CancellationTokenSource)
            Work = task
            _bytes = bytes
            _stopSource = stopSource
            task.ContinueWith(Sub(done)
                                  Dim actualBytes = 0
                                  Try
                                      If done.IsCompletedSuccessfully Then actualBytes = resultBytes(done.Result)
                                  Finally
                                      Finished(actualBytes)
                                  End Try
                              End Sub,
                              CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
        End Sub

        Private Sub Finished(actualBytes As Integer)
            SyncLock _gate
                _finished = True
                SetBytes(If(_released, 0, actualBytes))
            End SyncLock
        End Sub

        Private Sub SetBytes(value As Integer)
            Interlocked.Add(_reserved, CLng(value) - _bytes)
            _bytes = value
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            SyncLock _gate
                If _released Then Return
                _released = True
                ' In-flight output still owns its reservation even if the viewport no longer needs it.
                If _finished Then SetBytes(0)
            End SyncLock
            Try
                If Not Work.IsCompleted Then _stopSource.Cancel()
            Finally
                _stopSource.Dispose()
            End Try
        End Sub
    End Class
End Module
