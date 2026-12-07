param([Parameter(Mandatory)][string] $Path, [string] $PresentMonPath)

$ErrorActionPreference = 'Stop'
$lines = Get-Content -LiteralPath $Path
if ($lines.Count -lt 3 -or $lines[0] -notin 'qpc_frequency,discarded_samples', 'qpc_frequency,discarded_samples,process_id' -or
    $lines[2] -ne 'qpc,hwnd,event_id,value') { throw 'Invalid LakeUI timeline.' }
$meta = $lines[0..1] | ConvertFrom-Csv
$frequency = [long]$meta.qpc_frequency
if ($frequency -le 0) { throw 'Invalid QPC frequency.' }
$events = @($lines | Select-Object -Skip 2 | ConvertFrom-Csv | ForEach-Object {
    [pscustomobject]@{ Qpc = [long]$_.qpc; Hwnd = [long]$_.hwnd; Id = [int]$_.event_id; Value = [long]$_.value }
})

function Get-Stats([double[]] $Ticks, [int] $Decimals = 2) {
    if ($Ticks.Count -eq 0) { return 'n/a' }
    $sorted = @($Ticks | Sort-Object)
    $scale = 1000.0 / $frequency
    "{0:F$Decimals} / {1:F$Decimals} / {2:F$Decimals} ms" -f ($sorted[[int][Math]::Floor(($sorted.Count - 1) / 2)] * $scale),
        ($sorted[[int][Math]::Ceiling($sorted.Count * 0.95) - 1] * $scale), ($sorted[-1] * $scale)
}

function Get-Intervals($Events) {
    $previous = $null
    foreach ($event in ($Events | Sort-Object Qpc)) {
        if ($null -ne $previous) { $event.Qpc - $previous }
        $previous = $event.Qpc
    }
}

function Get-CallSpans($Events, [int] $StartId, [int] $EndId) {
    $starts = @{}
    foreach ($event in $Events) {
        if ($event.Id -eq $StartId) { $starts[$event.Hwnd] = $event.Qpc }
        if ($event.Id -eq $EndId -and $starts.ContainsKey($event.Hwnd)) {
            $start = $starts[$event.Hwnd]
            [pscustomobject]@{ Hwnd = $event.Hwnd; Start = $start; End = $event.Qpc; Ticks = $event.Qpc - $start }
            $starts.Remove($event.Hwnd)
        }
    }
}

function Get-Overlap($Spans, [long] $Start, [long] $End) {
    $ticks = 0L
    $coveredThrough = $Start
    foreach ($span in ($Spans | Sort-Object Start)) {
        $last = [Math]::Min($span.End, $End)
        $first = [Math]::Max($span.Start, $coveredThrough)
        if ($last -le $first) { continue }
        $ticks += $last - $first
        $coveredThrough = $last
    }
    return '{0:F2} ms' -f ($ticks * 1000.0 / $frequency)
}

function Get-DxgiSamples($Events, $Accepted) {
    $markers = @{}
    $segments = @{}
    foreach ($event in $Events) {
        switch ($event.Id) {
            26 { $markers[$event.Hwnd] = $event }
            27 {
                $marker = $markers[$event.Hwnd]
                if ($null -ne $marker -and $marker.Qpc -eq $event.Qpc) {
                    $epoch = $marker.Value -shr 32
                    $submission = $Accepted[$marker.Value]
                    if ($null -ne $submission -and $submission.Hwnd -eq $event.Hwnd -and $submission.Qpc -le $event.Qpc -and $event.Value -gt 0) {
                        [pscustomobject]@{ Key = $marker.Value; Epoch = $epoch; Refresh = $event.Value; Segment = [int]$segments[$epoch] }
                    }
                    $markers.Remove($event.Hwnd)
                }
            }
            28 {
                $segments[$event.Value] = 1 + [int]$segments[$event.Value]
                $markers.Remove($event.Hwnd)
            }
        }
    }
}

function Get-PresentMonMatches($Events, [string] $CsvPath, [int] $ProcessId) {
    $header = Get-Content -LiteralPath $CsvPath -TotalCount 1
    $columns = $header -split ',' | ForEach-Object { $_.Trim('"') }
    foreach ($column in 'ProcessID', 'SwapChainAddress', 'Runtime', 'QPCTime', 'Dropped', 'msUntilDisplayed') {
        if ($column -notin $columns) { throw "PresentMon CSV lacks $column. Use legacy metrics with raw QPC and display tracking." }
    }
    $rows = @(Import-Csv -LiteralPath $CsvPath | Where-Object { $_.ProcessID -eq "$ProcessId" -and $_.Runtime -eq 'DXGI' } | ForEach-Object {
        $qpc = 0L
        if (-not [long]::TryParse($_.QPCTime, [ref]$qpc) -or $qpc -le 0) { throw 'PresentMon QPCTime must be a raw counter value.' }
        [pscustomobject]@{ Qpc = $qpc; Csv = $_ }
    } | Sort-Object Qpc)

    # Associate the accepted key with its preceding successful call on the same host.
    $starts = @{}
    $ends = @{}
    $calls = @(foreach ($event in $Events) {
        switch ($event.Id) {
            10 {
                $starts[$event.Hwnd] = if ($starts.ContainsKey($event.Hwnd)) { $null } else { $event.Qpc }
                $ends.Remove($event.Hwnd)
            }
            4 {
                $start = $starts[$event.Hwnd]
                $starts.Remove($event.Hwnd)
                $ends.Remove($event.Hwnd)
                if ($null -ne $start -and $event.Qpc -ge $start) {
                    $call = [pscustomobject]@{ Start = $start; End = $event.Qpc; Key = 0L; Row = -1 }
                    if ($event.Value -eq 0) { $ends[$event.Hwnd] = $call }
                    $call
                }
            }
            24 {
                if ($ends.ContainsKey($event.Hwnd)) {
                    $ends[$event.Hwnd].Key = $event.Value
                    $ends.Remove($event.Hwnd)
                }
            }
        }
    })

    # A match must be unique in both directions, including calls that never succeeded.
    $claims = @{}
    $first = 0
    foreach ($call in ($calls | Sort-Object Start)) {
        while ($first -lt $rows.Count -and $rows[$first].Qpc -lt $call.Start) { $first++ }
        if ($first -eq $rows.Count -or $rows[$first].Qpc -gt $call.End) { continue }
        for ($i = $first; $i -lt $rows.Count -and $rows[$i].Qpc -le $call.End; $i++) {
            $claims[$i] = 1 + [int]$claims[$i]
        }
        if ($first + 1 -eq $rows.Count -or $rows[$first + 1].Qpc -gt $call.End) { $call.Row = $first }
    }
    $byKey = @{}
    foreach ($call in $calls) {
        if ($call.Key -le 0 -or $call.Row -lt 0 -or $claims[$call.Row] -ne 1) { continue }
        $row = $rows[$call.Row]
        if ($row.Csv.SwapChainAddress -notmatch '^(?:0x)?[0-9a-f]+$' -or $row.Csv.SwapChainAddress -match '^(?:0x)?0+$') { continue }
        $state = 'unknown'
        $latency = 0.0
        if ($row.Csv.Dropped -eq '1') { $state = 'not displayed' }
        elseif ($row.Csv.Dropped -eq '0' -and [double]::TryParse($row.Csv.msUntilDisplayed,
                [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$latency) -and
                $latency -ge 0 -and -not [double]::IsInfinity($latency)) { $state = 'displayed' }
        $byKey[$call.Key] = [pscustomobject]@{
            Qpc = $row.Qpc; Chain = $row.Csv.SwapChainAddress; State = $state; Delay = $latency * $frequency / 1000.0
        }
    }
    return $byKey
}

function Write-PresentMonReport($Keys, $Matches) {
    $displayed = 0
    $notDisplayed = 0
    $delays = [System.Collections.Generic.List[double]]::new()
    $intervals = [System.Collections.Generic.List[double]]::new()
    $previous = $null
    $previousKey = 0L
    foreach ($key in ($Keys | Sort-Object)) {
        $match = $Matches[$key]
        if ($null -ne $match -and $match.State -eq 'displayed') {
            $displayed++
            $delays.Add($match.Delay)
            if ($null -ne $previous -and $key -eq $previousKey + 1 -and ($key -shr 32) -eq ($previousKey -shr 32) -and
                $match.Chain -eq $previous.Chain) {
                $delta = ($match.Qpc - $previous.Qpc) + ($match.Delay - $previous.Delay)
                if ($delta -gt 0) { $intervals.Add($delta) }
            }
            $previous = $match
            $previousKey = $key
        } else {
            if ($null -ne $match -and $match.State -eq 'not displayed') { $notDisplayed++ }
            $previous = $null
        }
    }
    Write-Output "  PresentMon: displayed=$displayed, not displayed=$notDisplayed, unknown=$($Keys.Count - $displayed - $notDisplayed) of $($Keys.Count) textbox submissions."
    Write-Output "  PresentMon Present to display: $(Get-Stats $delays.ToArray())"
    Write-Output "  PresentMon adjacent displayed interval ($($intervals.Count) pairs): $(Get-Stats $intervals.ToArray())"
}

$presentMon = $null
if ($PresentMonPath) {
    if ([int]$meta.process_id -le 0) { throw 'PresentMon correlation needs a LakeUI timeline with process_id.' }
    $presentMon = Get-PresentMonMatches $events $PresentMonPath ([int]$meta.process_id)
}

Write-Output "Samples retained: $($events.Count); discarded: $($meta.discarded_samples). Durations: p50 / p95 / max."
$targets = @($events | Where-Object Id -eq 1 | Group-Object Hwnd)
if ($targets.Count -eq 0) { Write-Output 'No wheel input recorded.'; return }
$presents = @(Get-CallSpans $events 10 4)
$commits = @(Get-CallSpans $events 12 13)
$renders = @(Get-CallSpans $events 8 9)
$acceptedDxgi = @{}
foreach ($event in ($events | Where-Object Id -eq 24)) { $acceptedDxgi[$event.Value] = $event }
$dxgiStats = @(Get-DxgiSamples $events $acceptedDxgi)
foreach ($target in $targets) {
    $wheel = @($target.Group | Sort-Object Qpc)
    $sessions = [System.Collections.Generic.List[object]]::new()
    $start = 0
    for ($i = 1; $i -lt $wheel.Count; $i++) {
        if ($wheel[$i].Qpc - $wheel[$i - 1].Qpc -lt $frequency / 2) { continue }
        $sessions.Add(@{ First = $wheel[$start].Qpc; Last = $wheel[$i - 1].Qpc; Count = $i - $start })
        $start = $i
    }
    $sessions.Add(@{ First = $wheel[$start].Qpc; Last = $wheel[-1].Qpc; Count = $wheel.Count - $start })
    $number = 0
    foreach ($session in $sessions) {
        $number++
        $from = $session.First
        $to = $session.Last + $frequency / 3
        $interval = @($events | Where-Object { $_.Qpc -ge $from -and $_.Qpc -le $to })
        $box = @($interval | Where-Object Hwnd -eq ([long]$target.Name))
        $publication = @($box | Where-Object Id -eq 5 | Sort-Object Qpc)
        $render = @($renders | Where-Object { $_.Hwnd -eq [long]$target.Name -and $_.End -ge $from -and $_.Start -le $to })
        $present = @($presents | Where-Object { $_.End -ge $from -and $_.Start -le $to })
        $commit = @($commits | Where-Object { $_.End -ge $from -and $_.Start -le $to })
        Write-Output "HWND $($target.Name), scroll $number/$($sessions.Count): wheel=$($session.Count), publications=$($publication.Count)"
        $samples = @($box | Where-Object { $_.Id -in 2, 14 } | Sort-Object Qpc)
        Write-Output "  Scroll sample interval (including merged): $(Get-Stats @(Get-Intervals $samples))"
        $recoverySteps = @{}
        foreach ($step in ($box | Where-Object Id -eq 21)) { $recoverySteps[$step.Qpc] = $step.Value }
        $largestRecoveryGap = 0L
        $boundedStep = 0L
        for ($i = 1; $i -lt $samples.Count; $i++) {
            $gap = $samples[$i].Qpc - $samples[$i - 1].Qpc
            $step = $recoverySteps[$samples[$i].Qpc]
            if ($step -gt 0 -and $step -lt $gap -and $gap -gt $largestRecoveryGap) {
                $largestRecoveryGap = $gap
                $boundedStep = $step
            }
        }
        if ($largestRecoveryGap -gt 0) {
            $scale = 1000.0 / $frequency
            Write-Output ('  Largest bounded scroll recovery: {0:F2} ms elapsed, {1:F2} ms integrated' -f ($largestRecoveryGap * $scale), ($boundedStep * $scale))
        }
        $deadlines = @($box | Where-Object { $_.Id -eq 15 -and $_.Value -gt 0 -and $_.Qpc -ge $_.Value })
        $handoffs = @{}
        $entries = @{}
        $returns = @{}
        $exits = @{}
        $driverDeadlines = @{}
        foreach ($marker in $box) {
            if ($marker.Id -eq 16) { $handoffs[$marker.Qpc] = $marker.Value }
            if ($marker.Id -eq 17) { $entries[$marker.Qpc] = $marker.Value }
            if ($marker.Id -eq 18) { $returns[$marker.Qpc] = $marker.Value }
            if ($marker.Id -eq 19) { $exits[$marker.Qpc] = $marker.Value }
            if ($marker.Id -eq 20) { $driverDeadlines[$marker.Qpc] = $marker.Value }
        }
        $dispatches = @($deadlines | ForEach-Object {
            $handoff = $handoffs[$_.Qpc]
            $entry = $entries[$_.Qpc]
            if ($null -ne $handoff -and $null -ne $entry -and $handoff -gt 0 -and $entry -ge $handoff -and $entry -le $_.Qpc) {
                $timerEnd = [Math]::Max($_.Value, $handoff)
                $queueEnd = [Math]::Max($timerEnd, $entry)
                [pscustomobject]@{ Qpc = $_.Qpc; Timer = $timerEnd - $_.Value; UiQueue = $queueEnd - $timerEnd; UiTick = $_.Qpc - $queueEnd }
            }
        })
        Write-Output "  Scheduled callback lateness: $(Get-Stats @($deadlines | ForEach-Object { $_.Qpc - $_.Value }))"
        if ($deadlines.Count -gt 0) {
            $late = $deadlines | Sort-Object { $_.Qpc - $_.Value } -Descending | Select-Object -First 1
            $split = $dispatches | Where-Object Qpc -eq $late.Qpc | Select-Object -First 1
            if ($null -ne $split) {
                $scale = 1000.0 / $frequency
                Write-Output ('  Worst deadline split: before handoff={0:F2} ms, waiting for UI={1:F2} ms, inside UI tick={2:F2} ms' -f ($split.Timer * $scale), ($split.UiQueue * $scale), ($split.UiTick * $scale))
                $exit = $exits[$late.Qpc]
                $returned = $returns[$late.Qpc]
                if ($exit -gt 0 -and $returned -ge $exit -and $returned -le $handoffs[$late.Qpc]) {
                    $callbackTicks = [Math]::Max(0L, $exit - $late.Value)
                    $returnTicks = [Math]::Max(0L, $returned - [Math]::Max($exit, $late.Value))
                    $remainingTicks = $split.Timer - $callbackTicks - $returnTicks
                    Write-Output ('  Before handoff: previous UI tick not finished={0:F2} ms, synchronous return wait={1:F2} ms, remaining={2:F2} ms' -f ($callbackTicks * $scale), ($returnTicks * $scale), ($remainingTicks * $scale))
                }
                $driverDeadline = $driverDeadlines[$late.Qpc]
                if ($driverDeadline -gt 0 -and $driverDeadline -le $handoffs[$late.Qpc]) {
                    Write-Output ('  Driver deadline minus textbox deadline: {0:F2} ms; driver deadline to handoff: {1:F2} ms' -f (($driverDeadline - $late.Value) * $scale), (($handoffs[$late.Qpc] - $driverDeadline) * $scale))
                }
            }
            Write-Output "  Worst deadline overlap: textbox render=$(Get-Overlap $render $late.Value $late.Qpc), Present (all hosts)=$(Get-Overlap $present $late.Value $late.Qpc), DX11 commit=$(Get-Overlap $commit $late.Value $late.Qpc)"
        }
        Write-Output "  Requested sample interval: $(Get-Stats @(Get-Intervals ($box | Where-Object Id -eq 2)))"
        Write-Output "  Coalesced subpixel samples: $(@($box | Where-Object Id -eq 14).Count)"
        Write-Output "  Publication interval:  $(Get-Stats @(Get-Intervals $publication))"
        $recorded = [System.Collections.Generic.HashSet[long]]::new()
        foreach ($frame in ($box | Where-Object Id -eq 3)) { [void]$recorded.Add($frame.Qpc) }
        $gpuDraws = @($box | Where-Object { $_.Id -eq 30 -and $_.Value -ge 0 -and $recorded.Contains($_.Qpc) })
        if ($gpuDraws.Count -gt 0) {
            Write-Output "  DX12 textbox GPU drawing ($($gpuDraws.Count)): $(Get-Stats @($gpuDraws | ForEach-Object { $_.Value * ($frequency / 1000000000.0) }) 3)"
            $timedDraws = [System.Collections.Generic.HashSet[long]]::new()
            foreach ($draw in $gpuDraws) { [void]$timedDraws.Add($draw.Qpc) }
            $submit = @($box | Where-Object { $_.Id -eq 31 -and $_.Value -ge 0 -and $timedDraws.Contains($_.Qpc) })
            $gpuStart = @($box | Where-Object { $_.Id -eq 32 -and $timedDraws.Contains($_.Qpc) })
            Write-Output "  DX12 textbox record ready to execute ($($submit.Count)): $(Get-Stats @($submit | ForEach-Object Value) 3)"
            Write-Output "  DX12 textbox execute to GPU start, estimated ($($gpuStart.Count)): $(Get-Stats @($gpuStart | ForEach-Object Value) 3)"
        }
        $memberKeys = [System.Collections.Generic.HashSet[long]]::new()
        foreach ($member in ($box | Where-Object Id -eq 25)) { [void]$memberKeys.Add($member.Value) }
        if ($memberKeys.Count -gt 0) {
            $atlasHosts = [System.Collections.Generic.HashSet[long]]::new()
            foreach ($key in $memberKeys) {
                $submission = $acceptedDxgi[$key]
                if ($null -ne $submission) { [void]$atlasHosts.Add($submission.Hwnd) }
            }
            $copies = @($interval | Where-Object { $_.Id -eq 29 -and $_.Value -ge 0 -and $atlasHosts.Contains($_.Hwnd) })
            Write-Output "  DX12 Atlas serial GPU copies ($($copies.Count)): $(Get-Stats @($copies | ForEach-Object { $_.Value * ($frequency / 1000000000.0) }) 3)"
            $matched = [System.Collections.Generic.HashSet[long]]::new()
            $refreshDeltas = @(foreach ($group in ($dxgiStats | Group-Object Epoch)) {
                $previous = $null
                foreach ($stat in $group.Group) {
                    if ($memberKeys.Contains($stat.Key)) {
                        [void]$matched.Add($stat.Key)
                        if ($null -ne $previous -and $previous.Segment -eq $stat.Segment -and $stat.Key -eq $previous.Key + 1 -and
                            $stat.Refresh -ge $previous.Refresh -and $memberKeys.Contains($previous.Key)) {
                            $stat.Refresh - $previous.Refresh
                        }
                    }
                    $previous = $stat
                }
            })
            $cadence = 'no usable consecutive cadence'
            if ($refreshDeltas.Count -gt 0) {
                $range = $refreshDeltas | Measure-Object -Minimum -Maximum
                $cadence = "refresh delta min/max=$($range.Minimum)/$($range.Maximum) (unmatched intervals unknown)"
            }
            Write-Output "  DXGI: $($matched.Count)/$($memberKeys.Count) textbox submissions matched; $($refreshDeltas.Count) adjacent pairs; $cadence."
            if ($null -ne $presentMon) { Write-PresentMonReport $memberKeys $presentMon }
        } elseif ($null -ne $presentMon) {
            Write-Output '  PresentMon: no DX12 Atlas submissions available for textbox attribution.'
        }
        Write-Output "  Textbox render calls:   $(Get-Stats @($render | ForEach-Object Ticks))"
        Write-Output "  Present calls (all hosts): $(Get-Stats @($present | ForEach-Object Ticks))"
        Write-Output "  DX11 composition commits: $(Get-Stats @($commit | ForEach-Object Ticks))"
        if ($publication.Count -gt 0) { Write-Output "  First wheel to publication: $((1000.0 * ($publication[0].Qpc - $from) / $frequency).ToString('F2')) ms" }
        Write-Output "  Busy: render/atlas=$(@($interval | Where-Object Id -eq 7).Count), Present=$(@($interval | Where-Object { $_.Id -eq 4 -and $_.Value -eq [int]0x887A000A }).Count)"
    }
}
