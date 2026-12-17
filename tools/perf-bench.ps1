#requires -Version 7.5
<#
.SYNOPSIS
Read-only observation of an existing process. Never launches or manipulates the target.
.EXAMPLE
./tools/perf-bench.ps1 -TargetPid 1234 -Build abc123 -Variant A -Round 1 -Scene S0 -Case compact-fixed-light -Output a1.json -DiagOffConfirmed
.EXAMPLE
./tools/perf-bench.ps1 -Summarize (Get-ChildItem ./runs/*.json).FullName | ConvertTo-Json -Depth 8
.DESCRIPTION
Use the same Case for paired runs (include display, DPI, Hz, power, settings and
scenario subtype). Alternate A1 B1 A2 B2 A3 B3. Confirm SHIMA_DIAG is off
in the target at launch. This script cannot verify the target environment.
Keep trace and instrumentation runs separate from scored runs. Output is
create-only JSON. Unknown measurements are null, never synthetic zeros.
Pass measured external counters as -Metrics @{ FirstFrameMs = ... } if available.

Drive scenarios separately in an isolated test environment. No real clipboard.
S0 Start near launch. Specify dot/capsule, fixed/follow, fixed/adaptive.
S1 Replay the same 120s lyrics/spectrum track with pause, resume, seek and output change.
S2 Fixed seed/theme. Run short, overflow and blank subtitle separately for 60s;
   use -Case paused -Seconds 30 for a separate paused observation.
S3 Separate 120s lock, display-off and fullscreen with/without audio. Also test
   overlapping reasons and same-window F11. Exclude actual sleep from scored runs.
S4 Start immediately after 20 settings/tray/preview cycles. Inspect 60s and 660s.
S5 Warm up 15min, then 2-4h. Every 15min replay synthetic bursts and return
   to idle. Compare checkpoint slopes to a separate no-op control.
#>
[CmdletBinding(DefaultParameterSetName='Sample')]
param(
    [Parameter(Mandatory,ParameterSetName='Summary')][string[]]$Summarize,
    [Parameter(Mandatory,ParameterSetName='Sample')][ValidateRange(1,2147483647)][int]$TargetPid,
    [Parameter(Mandatory,ParameterSetName='Sample')][ValidateSet('S0','S1','S2','S3','S4','S5')][string]$Scene,
    [Parameter(Mandatory,ParameterSetName='Sample')][ValidateSet('A','B')][string]$Variant,
    [Parameter(Mandatory,ParameterSetName='Sample')][string]$Build,
    [Parameter(Mandatory,ParameterSetName='Sample')][string]$Case,
    [Parameter(Mandatory,ParameterSetName='Sample')][ValidateRange(1,10000)][int]$Round,
    [Parameter(Mandatory,ParameterSetName='Sample')][string]$Output,
    [ValidateRange(1,86400)][int]$Seconds,
    [ValidateRange(0,86400)][int]$WarmupSeconds,
    [ValidateRange(0.1,60)][double]$IntervalSeconds = 5,
    [switch]$DiagOffConfirmed,
    [hashtable]$Metrics = @{}
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
function Get-Distribution([double[]]$Values) {
    if (!$Values.Length) { return $null }
    [Array]::Sort($Values)
    $mid = $Values.Length -shr 1
    $median = if ($Values.Length % 2) { $Values[$mid] } else { ($Values[$mid-1]+$Values[$mid])/2 }
    [ordered]@{ N=$Values.Length; Min=$Values[0]; Median=$median; Max=$Values[-1] }
}

function Get-HourlySlope($Rows, $Key) {
    if ($Rows.Count -lt 2) { return $null }
    $mean = ($Rows.Elapsed | Measure-Object -Average).Average
    $xy = $xx = 0.0
    foreach ($row in $Rows) {
        $x = $row.Elapsed - $mean
        $xy += $x * $row[$Key]
        $xx += $x * $x
    }
    if ($xx -gt 0) { return 3600 * $xy / $xx }
}

if ($PSCmdlet.ParameterSetName -eq 'Summary') {
    $runs = foreach ($file in $Summarize) {
        $run = Get-Content -LiteralPath $file -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable -DateKind String
        if ($run.Schema -ne 1 -or !$run.Valid) { throw "Invalid run: $file" }
        $run
    }
    foreach ($group in ($runs | Group-Object Scene,Case,Seconds,WarmupSeconds,IntervalSeconds)) {
        $orderedRuns = @($group.Group | Sort-Object StartedUtc)
        $paired = ($orderedRuns.Count % 2 -eq 0) -and
            ($orderedRuns.Count -ge 6 -or $orderedRuns[0].Scene -eq 'S5')
        $lastEnd = ''
        for ($i=0; $i -lt $orderedRuns.Count; $i++) {
            $run = $orderedRuns[$i]
            if (!$run.DiagOffConfirmed -or !$run.StandardDuration -or
                $run.Round -ne (($i -shr 1)+1) -or $run.Variant -ne @('A','B')[$i%2] -or
                $run.StartedUtc -lt $lastEnd -or $run.Build -ne $orderedRuns[$i%2].Build) {
                $paired = $false
            }
            $lastEnd = $run.EndedUtc
        }
        foreach ($subset in ($orderedRuns | Group-Object Variant,Build)) {
            $stats = [ordered]@{}
            foreach ($key in $subset.Group[0].Results.Keys) {
                $values = @(foreach ($item in $subset.Group) {
                    if ($null -ne $item.Results[$key]) { $item.Results[$key] }
                })
                $stats[$key] = Get-Distribution $values
            }
            [pscustomobject]@{
                Scenario=$group.Name; Variant=$subset.Group[0].Variant; Build=$subset.Group[0].Build
                PairedProtocol=$paired; Distribution=$stats
                Runs=@($subset.Group | Select-Object Round,StartedUtc,Results)
            }
        }
    }
    return
}

$duration = @{ S0=120; S1=120; S2=60; S3=120; S4=660; S5=7200 }[$Scene]
$warmup = switch ($Scene) { S0 {30} S5 {900} default {0} }
if (!$PSBoundParameters.ContainsKey('Seconds')) { $Seconds = $duration }
if (!$PSBoundParameters.ContainsKey('WarmupSeconds')) { $WarmupSeconds = $warmup }
$standard = $WarmupSeconds -eq $warmup -and ($Seconds -eq $duration -or
    ($Scene -eq 'S2' -and $Case -match 'paused' -and $Seconds -eq 30) -or
    ($Scene -eq 'S5' -and $Seconds -ge 7200 -and $Seconds -le 14400))
$results = [ordered]@{
    FirstFrameMs=$null; InteractiveMs=$null; AllocationMiBPerSecond=$null; Gen0=$null
    FrameP50Ms=$null; FrameP95Ms=$null; FrameP99Ms=$null; FrameMaxMs=$null
    OverDoubleBudgetPercent=$null; RecoveryP95Ms=$null; TimerCallbacks=$null
    ThreadWakeups=$null; SystemWakeups=$null
}
foreach ($key in $Metrics.Keys) {
    if (!$results.Contains($key) -or $null -eq $Metrics[$key] -or
        ![double]::IsFinite($Metrics[$key]) -or [double]$Metrics[$key] -lt 0) {
        throw "Unknown or invalid metric: $key"
    }
    $results[$key] = [double]$Metrics[$key]
}

$path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $path) { throw "Output already exists: $path" }
$process = Get-Process -Id $TargetPid
$identity = $process.StartTime.ToUniversalTime()
$rows = [Collections.Generic.List[object]]::new()
$record = [ordered]@{
    Schema=1; Valid=$false; Scene=$Scene; Case=$Case; Variant=$Variant; Build=$Build; Round=$Round
    TargetPid=$TargetPid; ProcessStartUtc=$identity.ToString('o'); StartedUtc=[datetime]::UtcNow.ToString('o')
    DiagOffConfirmed=[bool]$DiagOffConfirmed; StandardDuration=$standard
    Seconds=$Seconds; WarmupSeconds=$WarmupSeconds; IntervalSeconds=$IntervalSeconds
    Samples=$rows; Results=$results
}

function Wait-UntilSample([double]$Due) {
    while (($remaining = $Due - $watch.Elapsed.TotalSeconds) -gt 0) {
        if ($process.WaitForExit([int][math]::Ceiling($remaining*1000))) { throw 'Target exited' }
    }
    $process.Refresh()
    if ($process.HasExited -or $process.StartTime.ToUniversalTime() -ne $identity) {
        throw 'Target exited or changed'
    }
}

try {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    Wait-UntilSample $WarmupSeconds
    $watch.Restart()
    $due = 0.0
    while ($true) {
        Wait-UntilSample $due
        $cpu = $process.TotalProcessorTime.TotalSeconds
        $elapsed = $watch.Elapsed.TotalSeconds
        $rows.Add([ordered]@{
            Due=$due; Elapsed=$elapsed; CpuSeconds=$cpu
            PrivateMiB=$process.PrivateMemorySize64 / 1MB; WorkingSetMiB=$process.WorkingSet64 / 1MB
            Handles=$process.HandleCount; Threads=$process.Threads.Count
        })
        if ($due -eq $Seconds) { break }
        $due = [math]::Min([double]$Seconds, ([math]::Floor($elapsed/$IntervalSeconds)+1)*$IntervalSeconds)
        if ($Scene -eq 'S4' -and $elapsed -lt 60) { $due = [math]::Min($due, 60.0) }
        if ($Scene -eq 'S5') { $due = [math]::Min($due, ([math]::Floor($elapsed/900)+1)*900) }
    }
    if ($process.HasExited) { throw 'Target exited' }
    $rate = ($rows[-1].CpuSeconds-$rows[0].CpuSeconds)/($rows[-1].Elapsed-$rows[0].Elapsed)
    $results.SingleCorePercent = 100*$rate
    $results.CpuSecondsPerMinute = 60*$rate
    $record.SampleDistribution = [ordered]@{}
    foreach ($key in 'PrivateMiB','WorkingSetMiB','Handles','Threads') {
        $dist = Get-Distribution @($rows | ForEach-Object { $_[$key] })
        $record.SampleDistribution[$key] = $dist
        $results[$key] = $dist.Median
    }
    if ($Scene -eq 'S4') {
        foreach ($at in 60,660) {
            $point = @($rows | Where-Object { $_.Due -eq $at })
            foreach ($key in 'PrivateMiB','WorkingSetMiB','Handles','Threads') {
                $results["${key}At${at}s"] = if ($point.Count) { $point[0][$key] }
            }
        }
    }
    if ($Scene -eq 'S5') {
        $points = @($rows | Where-Object { $_.Due % 900 -eq 0 })
        foreach ($key in 'PrivateMiB','WorkingSetMiB','Handles','Threads') {
            $results["${key}PerHour"] = Get-HourlySlope $points $key
            $results["${key}LastHourMedian"] = (Get-Distribution @($rows | Where-Object {
                $_.Elapsed -ge $elapsed-3600
            } | ForEach-Object { $_[$key] })).Median
        }
    }
    $record.Valid=$true
}
finally {
    $process.Dispose()
    $record.EndedUtc = [datetime]::UtcNow.ToString('o')
    $json = ConvertTo-Json -InputObject $record -Depth 7
    $stream = [IO.File]::Open($path, 'CreateNew', 'Write', 'None')
    try { $stream.Write([Text.Encoding]::UTF8.GetBytes($json)) } finally { $stream.Dispose() }
}
[pscustomobject]$results
