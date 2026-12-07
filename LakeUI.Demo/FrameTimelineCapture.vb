Imports System.Diagnostics
Imports System.Diagnostics.Tracing
Imports System.IO
Imports System.Text

' Opt-in Demo recorder. The rendering thread only appends to this bounded buffer.
Friend NotInheritable Class FrameTimelineCapture
    Inherits EventListener

    Private Const Capacity As Integer = 32768
    Private ReadOnly entries(Capacity - 1) As Sample
    Private ReadOnly gate As New Object()
    Private count As Long

    Private Structure Sample
        Public Hwnd As Long
        Public Id As Integer
        Public Data As Long
        Public Qpc As Long
    End Structure

    Protected Overrides Sub OnEventSourceCreated(source As EventSource)
        If source.Name = "LakeUI-FrameTimeline" Then EnableEvents(source, EventLevel.Informational)
    End Sub

    Protected Overrides Sub OnEventWritten(e As EventWrittenEventArgs)
        If e.EventSource.Name <> "LakeUI-FrameTimeline" OrElse e.EventId <= 0 OrElse e.Payload Is Nothing OrElse e.Payload.Count <> 3 OrElse
           entries Is Nothing OrElse gate Is Nothing Then Return
        Dim sample As New Sample With {
            .Hwnd = CLng(e.Payload(0)), .Id = e.EventId, .Data = CLng(e.Payload(1)), .Qpc = CLng(e.Payload(2))
        }
        SyncLock gate
            entries(CInt(count Mod Capacity)) = sample
            count += 1
        End SyncLock
    End Sub

    Friend Sub WriteCsv(path As String)
        Dim snapshot As Sample()
        Dim lost As Long
        SyncLock gate
            lost = Math.Max(0L, count - Capacity)
            snapshot = New Sample(CInt(count - lost) - 1) {}
            For i = 0 To snapshot.Length - 1
                snapshot(i) = entries(CInt((lost + i) Mod Capacity))
            Next
        End SyncLock
        Using file As New FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
              writer As New StreamWriter(file, New UTF8Encoding(False))
            writer.WriteLine("qpc_frequency,discarded_samples,process_id")
            writer.WriteLine(FormattableString.Invariant($"{Stopwatch.Frequency},{lost},{Environment.ProcessId}"))
            writer.WriteLine("qpc,hwnd,event_id,value")
            For Each sample In snapshot
                writer.WriteLine(FormattableString.Invariant($"{sample.Qpc},{sample.Hwnd},{sample.Id},{sample.Data}"))
            Next
        End Using
    End Sub
End Class
