$ErrorActionPreference = 'Stop'
$path = [IO.Path]::GetTempFileName()
$presentMonPath = [IO.Path]::GetTempFileName()
try {
    $csv = @'
qpc_frequency,discarded_samples
1000,0
qpc,hwnd,event_id,value
90,100,8,0
100,100,1,-120
102,200,10,0
104,300,10,0
105,400,12,0
108,100,9,0
109,200,4,0
111,300,4,0
115,400,13,0
120,100,15,101
120,100,16,116
120,100,17,118
120,100,18,111
120,100,19,105
120,100,20,112
120,100,2,200
122,100,5,0
128,100,15,127
128,100,16,127
128,100,17,128
128,100,21,5
128,100,14,220
130,200,24,4294967297
131,100,25,4294967297
132,200,24,4294967298
133,100,25,4294967298
134,200,26,4294967297
134,200,27,500
135,200,26,4294967298
135,200,27,502
136,200,28,1
137,200,24,4294967299
138,100,25,4294967299
139,200,26,4294967299
139,200,27,503
140,200,24,4294967300
141,101,25,4294967300
142,200,26,4294967300
142,200,27,504
143,200,24,4294967301
144,100,25,4294967301
145,300,26,4294967301
145,300,27,505
146,200,24,8589934593
147,100,25,8589934593
148,200,26,8589934593
148,200,27,600
149,200,24,8589934595
150,100,25,8589934595
151,200,26,8589934595
151,200,27,602
152,200,24,8589934596
153,100,25,8589934596
154,200,26,8589934596
132,200,29,100000
137,200,29,200000
138,300,29,91000000
120,100,3,1
128,100,3,2
120,100,30,240000
128,100,30,420000
127,100,30,7200000
128,103,30,9900000
120,100,31,1
128,100,31,3
120,100,32,-1
128,100,32,4
127,100,32,30
'@
    $csv | Set-Content -LiteralPath $path
    $report = & (Join-Path $PSScriptRoot 'Measure-FrameTimeline.ps1') -Path $path
    $expected = @(
        ('  Scheduled callback lateness: {0:F2} / {1:F2} / {1:F2} ms' -f 1, 19)
        ('  Worst deadline split: before handoff={0:F2} ms, waiting for UI={1:F2} ms, inside UI tick={2:F2} ms' -f 15, 2, 2)
        ('  Before handoff: previous UI tick not finished={0:F2} ms, synchronous return wait={1:F2} ms, remaining={2:F2} ms' -f 4, 6, 5)
        ('  Driver deadline minus textbox deadline: {0:F2} ms; driver deadline to handoff: {1:F2} ms' -f 11, 4)
        ('  Largest bounded scroll recovery: {0:F2} ms elapsed, {1:F2} ms integrated' -f 8, 5)
        ('  Worst deadline overlap: textbox render={0:F2} ms, Present (all hosts)={1:F2} ms, DX11 commit={2:F2} ms' -f 7, 9, 10)
        '  Coalesced subpixel samples: 1'
        ('  DX12 Atlas serial GPU copies (2): {0:F3} / {1:F3} / {1:F3} ms' -f 0.10, 0.20)
        ('  DX12 textbox GPU drawing (2): {0:F3} / {1:F3} / {1:F3} ms' -f 0.24, 0.42)
        ('  DX12 textbox record ready to execute (2): {0:F3} / {1:F3} / {1:F3} ms' -f 1, 3)
        ('  DX12 textbox execute to GPU start, estimated (2): {0:F3} / {1:F3} / {1:F3} ms' -f -1, 4)
        '  DXGI: 5/7 textbox submissions matched; 1 adjacent pairs; refresh delta min/max=2/2 (unmatched intervals unknown).'
    )
    foreach ($line in $expected) {
        if ($report -cnotcontains $line) { throw "Expected report line: $line`n$($report -join "`n")" }
    }

    $csv -split '\r?\n' | Where-Object { $_ -notmatch '^\d+,\d+,(1[5-9]|2[0-9]|3[0-2]),' } | Set-Content -LiteralPath $path
    $legacy = & (Join-Path $PSScriptRoot 'Measure-FrameTimeline.ps1') -Path $path
    if ($legacy -cnotcontains '  Scheduled callback lateness: n/a') { throw 'Missing legacy fallback.' }
    if ($legacy -match '^  DXGI:') { throw 'Legacy trace unexpectedly reported DXGI evidence.' }
    $csv -split '\r?\n' | Where-Object { $_ -notmatch '^\d+,\d+,2[6-8],' } | Set-Content -LiteralPath $path
    $noStatistics = & (Join-Path $PSScriptRoot 'Measure-FrameTimeline.ps1') -Path $path
    if ($noStatistics -cnotcontains '  DXGI: 0/7 textbox submissions matched; 0 adjacent pairs; no usable consecutive cadence.') {
        throw 'Accepting submissions alone must not count as DXGI presentation evidence.'
    }
    @'
qpc_frequency,discarded_samples,process_id
1000,0,123
qpc,hwnd,event_id,value
100,100,1,-120
110,200,10,0
114,200,4,0
115,200,24,4294967297
116,100,25,4294967297
120,200,10,0
124,200,4,0
125,200,24,4294967298
126,100,25,4294967298
130,200,10,0
134,200,4,0
135,200,24,4294967299
136,100,25,4294967299
140,200,10,0
144,200,4,0
145,200,24,4294967300
146,100,25,4294967300
150,200,10,0
151,201,10,0
154,200,4,0
155,200,24,4294967301
156,201,4,-2005270518
157,100,25,4294967301
160,200,10,0
164,200,4,0
165,200,24,4294967302
166,101,25,4294967302
170,200,10,0
174,200,4,0
175,200,24,4294967303
176,100,25,4294967303
180,200,10,0
184,200,4,0
185,200,24,4294967304
186,100,25,4294967304
190,200,10,0
194,200,4,0
195,200,24,8589934593
196,100,25,8589934593
'@ | Set-Content -LiteralPath $path
    @'
ProcessID,SwapChainAddress,Runtime,QPCTime,Dropped,msUntilDisplayed
123,0x10,DXGI,111,0,7
999,0x10,DXGI,112,1,0
123,0x10,DXGI,121,0,9
123,0x10,DXGI,131,1,0
123,0x10,DXGI,141,0,5
123,0x20,DXGI,142,0,5
123,0x10,DXGI,152,0,5
123,0x10,DXGI,161,0,5
123,0x10,DXGI,171,0,7
123,0x20,DXGI,181,0,9
123,0x20,DXGI,191,0,7
'@ | Set-Content -LiteralPath $presentMonPath
    $report = & (Join-Path $PSScriptRoot 'Measure-FrameTimeline.ps1') -Path $path -PresentMonPath $presentMonPath
    $expected = @(
        '  PresentMon: displayed=5, not displayed=1, unknown=2 of 8 textbox submissions.'
        ('  PresentMon Present to display: {0:F2} / {1:F2} / {1:F2} ms' -f 7, 9)
        ('  PresentMon adjacent displayed interval (1 pairs): {0:F2} / {0:F2} / {0:F2} ms' -f 12)
    )
    foreach ($line in $expected) {
        if ($report -cnotcontains $line) { throw "Expected report line: $line`n$($report -join "`n")" }
    }
    'ProcessID,SwapChainAddress,Runtime,QPCTime,Dropped,msUntilDisplayed' | Set-Content -LiteralPath $presentMonPath
    $empty = & (Join-Path $PSScriptRoot 'Measure-FrameTimeline.ps1') -Path $path -PresentMonPath $presentMonPath
    if ($empty -cnotcontains '  PresentMon: displayed=0, not displayed=0, unknown=8 of 8 textbox submissions.') {
        throw 'Missing PresentMon rows must stay unknown.'
    }
    Write-Output 'Frame timeline analyzer passed (overlap, DXGI and PresentMon correlation, and legacy format).'
} finally {
    Remove-Item -LiteralPath $path, $presentMonPath
}
