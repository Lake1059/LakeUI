Imports Vortice.DirectComposition

' A non-blocking BeginFrame clock. Its deadlines are in the scheduler's QPC domain.
Friend NotInheritable Class D3D_CompositionFrameClock
    Friend Delegate Function TimingSource(owner As Control, ByRef rate As FrameStatistics) As Boolean

    Private Shared ReadOnly DefaultPeriod As Long = Stopwatch.Frequency \ 60
    Private ReadOnly _readTiming As TimingSource
    Private _period As Long
    Private _phase As Long
    Private _nextQuery As Long
    Private _nextDue As Long
    Private _routeEpoch As Integer = -1
    Private _missedTiming As Boolean

    Friend Sub New(Optional readTiming As TimingSource = Nothing)
        _readTiming = If(readTiming, AddressOf ReadCompositionTiming)
    End Sub

    Friend Sub Reset()
        _nextQuery = 0
        _nextDue = 0
        _period = 0
        _missedTiming = False
    End Sub

    Friend Function NextDeadline(owner As Control, now As Long, fps As Integer) As Long
        Dim route = RenderBackendStartup.RouteEpoch
        If route <> _routeEpoch Then Reset()
        If now >= _nextQuery OrElse route <> _routeEpoch Then
            _routeEpoch = route
            _nextQuery = now + Stopwatch.Frequency \ 4
            Dim rate As FrameStatistics
            If _readTiming(owner, rate) AndAlso AcceptTiming(rate, now) Then
                _missedTiming = False
            Else
                ' Tolerate one missing sample, but do not steer indefinitely by an old compositor phase.
                If _missedTiming Then _period = 0
                _missedTiming = True
            End If
        End If

        Dim periodTicks = If(_period > 0, _period, DefaultPeriod)
        Dim stride = RefreshStride(periodTicks, fps)
        Dim previous = If(_nextDue > 0, _nextDue, now)
        Dim interval = periodTicks * stride
        _nextDue = If(_period > 0, NextCompositionSlot(now, previous, _phase, periodTicks, stride),
                      Math.Max(now + interval \ 2, previous + interval))
        Return _nextDue
    End Function

    Private Shared Function ReadCompositionTiming(owner As Control, ByRef rate As FrameStatistics) As Boolean
        If RenderBackendStartup.Active = RenderBackend.Direct3D12 Then
            Dim atlas = D3D12StartupDispatch.FindPresenter(owner)?.Atlas
            Return atlas IsNot Nothing AndAlso atlas.TryGetCompositionTiming(rate)
        End If
        Return RenderBackendStartup.Active = RenderBackend.Direct3D11 AndAlso D3D_RenderCore.DeviceManager.TryGetCompositionTiming(rate)
    End Function

    Private Function AcceptTiming(rate As FrameStatistics, now As Long) As Boolean
        If rate.CurrentCompositionRate.Numerator <= 0 OrElse rate.CurrentCompositionRate.Denominator <= 0 OrElse
           rate.TimeFrequency <> Stopwatch.Frequency Then Return False
        Dim period = CLng(Stopwatch.Frequency * CDbl(rate.CurrentCompositionRate.Denominator) / rate.CurrentCompositionRate.Numerator)
        If period < Stopwatch.Frequency \ 1000 OrElse period > Stopwatch.Frequency \ 10 OrElse
           Math.Abs(rate.NextEstimatedFrameTime - rate.CurrentTime) > period * 4 OrElse
           Math.Abs(rate.CurrentTime - now) > period * 4 Then Return False
        Dim phase = rate.NextEstimatedFrameTime - Math.Min(period \ 2, Stopwatch.Frequency \ 200)
        If _period = period AndAlso _nextDue > 0 Then
            ' Ignore ordinary phase-estimate noise rather than inserting or dropping a whole slot.
            Dim errorTicks = phase - _phase
            errorTicks -= CLng(Math.Round(errorTicks / CDbl(period))) * period
            _phase += Math.Clamp(errorTicks, -period \ 16, period \ 16)
        Else
            _phase = phase
        End If
        _period = period
        Return True
    End Function

    Friend Shared Function NextCompositionSlot(now As Long, previous As Long, phase As Long, period As Long, stride As Long) As Long
        ' Deadlines already lead composition. A quarter-period guard here can skip an otherwise valid refresh after a late wakeup.
        Dim minGap = Math.Max(1L, Math.Min(period \ 8, Stopwatch.Frequency \ 1000))
        Dim earliest = Math.Max(now + minGap, previous + period * stride - period \ 4)
        Return Align(earliest, phase, period)
    End Function

    Friend Shared Function RefreshStride(period As Long, fps As Integer) As Long
        If fps <= 0 Then Return 1
        Dim ratio = Stopwatch.Frequency / (CDbl(period) * fps)
        ' Rates such as 119.88 and 120 Hz should both match a 60 FPS request at every second refresh.
        Return Math.Max(1L, CLng(Math.Ceiling(ratio - 0.002)))
    End Function

    Friend Function StartupLeadSeconds() As Single
        Return CSng(Math.Min(0.008, If(_period > 0, _period, DefaultPeriod) / (2.0 * Stopwatch.Frequency)))
    End Function

    Friend Function ScrollStepTicks(elapsedTicks As Long, fps As Integer) As Long
        Dim period = If(_period > 0, _period, DefaultPeriod)
        Return BoundScrollStep(elapsedTicks, period * RefreshStride(period, fps))
    End Function

    Friend Shared Function BoundScrollStep(elapsedTicks As Long, samplePeriod As Long) As Long
        ' Preserve ordinary cadence and one missed slot. After a longer stall, resume from the last
        ' sampled offset instead of applying all missed motion as one large jump.
        Dim recoveryStep = If(elapsedTicks > samplePeriod * 5 \ 2, samplePeriod * 2, elapsedTicks)
        ' The usual 50 ms cap must not truncate a normal sample at an explicit low frame rate.
        Return Math.Min(recoveryStep, Math.Max(samplePeriod, Stopwatch.Frequency \ 20))
    End Function

    Friend Function BringForwardForInput(now As Long, lastSample As Long) As Long
        If _period <= 0 OrElse _nextDue <= now Then Return _nextDue
        ' New input can use the next refresh slot; only autonomous settling uses the FPS stride.
        Dim candidate = Align(Math.Max(now, lastSample + _period * 3 \ 4), _phase, _period)
        _nextDue = Math.Min(_nextDue, candidate)
        Return _nextDue
    End Function

    Friend Shared Function Align(earliest As Long, phase As Long, period As Long) As Long
        Dim offset = (phase - earliest) Mod period
        Return earliest + If(offset < 0, offset + period, offset)
    End Function
End Class
