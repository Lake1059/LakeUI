Imports System.Diagnostics.Tracing

<EventSource(Name:="LakeUI-FrameTimeline")>
Friend NotInheritable Class D3D_FrameTimeline
    Inherits EventSource

    Friend Shared ReadOnly Log As New D3D_FrameTimeline()

    Private Sub New()
    End Sub

    <EventAttribute(1, Level:=EventLevel.Informational)>
    Public Sub ScrollInput(hwnd As Long, delta As Long, qpc As Long)
        WriteEvent(1, hwnd, delta, qpc)
    End Sub

    <EventAttribute(2, Level:=EventLevel.Informational)>
    Public Sub ScrollSample(hwnd As Long, offset1024 As Long, qpc As Long)
        WriteEvent(2, hwnd, offset1024, qpc)
    End Sub

    <EventAttribute(3, Level:=EventLevel.Informational)>
    Public Sub FrameRecorded(hwnd As Long, revision As Long, qpc As Long)
        WriteEvent(3, hwnd, revision, qpc)
    End Sub

    <EventAttribute(4, Level:=EventLevel.Informational)>
    Public Sub AtlasPresent(hwnd As Long, result As Long, qpc As Long)
        WriteEvent(4, hwnd, result, qpc)
    End Sub

    <EventAttribute(5, Level:=EventLevel.Informational)>
    Public Sub FramePublished(hwnd As Long, revision As Long, qpc As Long)
        WriteEvent(5, hwnd, revision, qpc)
    End Sub

    <EventAttribute(6, Level:=EventLevel.Informational)>
    Public Sub AtlasCopy(hwnd As Long, regions As Long, qpc As Long)
        WriteEvent(6, hwnd, regions, qpc)
    End Sub

    <EventAttribute(7, Level:=EventLevel.Informational)>
    Public Sub GpuBusy(hwnd As Long, kind As Long, qpc As Long)
        WriteEvent(7, hwnd, kind, qpc)
    End Sub

    <EventAttribute(8, Level:=EventLevel.Informational)>
    Public Sub RenderStarted(hwnd As Long, reserved As Long, qpc As Long)
        WriteEvent(8, hwnd, reserved, qpc)
    End Sub

    <EventAttribute(9, Level:=EventLevel.Informational)>
    Public Sub RenderFinished(hwnd As Long, reserved As Long, qpc As Long)
        WriteEvent(9, hwnd, reserved, qpc)
    End Sub

    <EventAttribute(10, Level:=EventLevel.Informational)>
    Public Sub PresentStarted(hwnd As Long, reserved As Long, qpc As Long)
        WriteEvent(10, hwnd, reserved, qpc)
    End Sub

    <EventAttribute(11, Level:=EventLevel.Informational)>
    Public Sub ScrollOnsetPhase(hwnd As Long, phase As Long, qpc As Long)
        WriteEvent(11, hwnd, phase, qpc)
    End Sub

    <EventAttribute(12, Level:=EventLevel.Informational)>
    Public Sub CompositionCommitStarted(hwnd As Long, reserved As Long, qpc As Long)
        WriteEvent(12, hwnd, reserved, qpc)
    End Sub

    <EventAttribute(13, Level:=EventLevel.Informational)>
    Public Sub CompositionCommitFinished(hwnd As Long, status As Long, qpc As Long)
        WriteEvent(13, hwnd, status, qpc)
    End Sub

    <EventAttribute(14, Level:=EventLevel.Informational)>
    Public Sub ScrollSampleSuppressed(hwnd As Long, offset1024 As Long, qpc As Long)
        WriteEvent(14, hwnd, offset1024, qpc)
    End Sub

    <EventAttribute(15, Level:=EventLevel.Informational)>
    Public Sub ScrollDeadlineReached(hwnd As Long, deadlineQpc As Long, actualQpc As Long)
        WriteEvent(15, hwnd, deadlineQpc, actualQpc)
    End Sub

    <EventAttribute(16, Level:=EventLevel.Informational)>
    Public Sub ScrollTimerHandoff(hwnd As Long, handoffQpc As Long, actualQpc As Long)
        WriteEvent(16, hwnd, handoffQpc, actualQpc)
    End Sub

    <EventAttribute(17, Level:=EventLevel.Informational)>
    Public Sub ScrollTimerUiEntry(hwnd As Long, uiEntryQpc As Long, actualQpc As Long)
        WriteEvent(17, hwnd, uiEntryQpc, actualQpc)
    End Sub

    <EventAttribute(18, Level:=EventLevel.Informational)>
    Public Sub ScrollPreviousTimerReturn(hwnd As Long, previousReturnQpc As Long, actualQpc As Long)
        WriteEvent(18, hwnd, previousReturnQpc, actualQpc)
    End Sub

    <EventAttribute(19, Level:=EventLevel.Informational)>
    Public Sub ScrollPreviousTimerUiExit(hwnd As Long, previousUiExitQpc As Long, actualQpc As Long)
        WriteEvent(19, hwnd, previousUiExitQpc, actualQpc)
    End Sub

    <EventAttribute(20, Level:=EventLevel.Informational)>
    Public Sub ScrollTimerDriverDeadline(hwnd As Long, driverDeadlineQpc As Long, actualQpc As Long)
        WriteEvent(20, hwnd, driverDeadlineQpc, actualQpc)
    End Sub

    <EventAttribute(21, Level:=EventLevel.Informational)>
    Public Sub ScrollRecoveryStep(hwnd As Long, boundedTicks As Long, qpc As Long)
        WriteEvent(21, hwnd, boundedTicks, qpc)
    End Sub

    <EventAttribute(22, Level:=EventLevel.Informational)>
    Public Sub ScrollPrefetchStarted(hwnd As Long, sampleQpc As Long, qpc As Long)
        WriteEvent(22, hwnd, sampleQpc, qpc)
    End Sub

    <EventAttribute(23, Level:=EventLevel.Informational)>
    Public Sub ScrollPrefetchFinished(hwnd As Long, sampleQpc As Long, qpc As Long)
        WriteEvent(23, hwnd, sampleQpc, qpc)
    End Sub

    <EventAttribute(24, Level:=EventLevel.Informational)>
    Public Sub AtlasPresentAccepted(hwnd As Long, timingKey As Long, qpc As Long)
        WriteEvent(24, hwnd, timingKey, qpc)
    End Sub

    <EventAttribute(25, Level:=EventLevel.Informational)>
    Public Sub AtlasMemberPublished(hwnd As Long, timingKey As Long, qpc As Long)
        WriteEvent(25, hwnd, timingKey, qpc)
    End Sub

    <EventAttribute(26, Level:=EventLevel.Informational)>
    Public Sub AtlasTimingSample(hwnd As Long, timingKey As Long, pollQpc As Long)
        WriteEvent(26, hwnd, timingKey, pollQpc)
    End Sub

    <EventAttribute(27, Level:=EventLevel.Informational)>
    Public Sub AtlasTimingRefreshCount(hwnd As Long, refreshCount As Long, pollQpc As Long)
        WriteEvent(27, hwnd, refreshCount, pollQpc)
    End Sub

    <EventAttribute(28, Level:=EventLevel.Informational)>
    Public Sub AtlasTimingBreak(hwnd As Long, timingEpoch As Long, pollQpc As Long)
        WriteEvent(28, hwnd, timingEpoch, pollQpc)
    End Sub

    <EventAttribute(29, Level:=EventLevel.Informational)>
    Public Sub AtlasGpuCopyDuration(hwnd As Long, nanoseconds As Long, submittedQpc As Long)
        WriteEvent(29, hwnd, nanoseconds, submittedQpc)
    End Sub

    <EventAttribute(30, Level:=EventLevel.Informational)>
    Public Sub TextBoxGpuDrawDuration(hwnd As Long, nanoseconds As Long, recordedQpc As Long)
        WriteEvent(30, hwnd, nanoseconds, recordedQpc)
    End Sub

    <EventAttribute(31, Level:=EventLevel.Informational)>
    Public Sub TextBoxSubmitDelay(hwnd As Long, qpcTicks As Long, recordedQpc As Long)
        WriteEvent(31, hwnd, qpcTicks, recordedQpc)
    End Sub

    <EventAttribute(32, Level:=EventLevel.Informational)>
    Public Sub TextBoxGpuStartDelay(hwnd As Long, signedQpcTicks As Long, recordedQpc As Long)
        WriteEvent(32, hwnd, signedQpcTicks, recordedQpc)
    End Sub

    <EventAttribute(33, Level:=EventLevel.Informational)>
    Public Sub ScrollAnimationRequested(hwnd As Long, distancePixels As Long, qpc As Long)
        WriteEvent(33, hwnd, distancePixels, qpc)
    End Sub

    <EventAttribute(34, Level:=EventLevel.Informational)>
    Public Sub ScrollRangeSample(hwnd As Long, maxOffset As Long, qpc As Long)
        WriteEvent(34, hwnd, maxOffset, qpc)
    End Sub
End Class
