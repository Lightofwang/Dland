#requires -Version 7.5
# Run with pwsh -File tools/perf-bench.tests.ps1. Targets only disposable pwsh processes.
$ErrorActionPreference = 'Stop'
$bench = Join-Path $PSScriptRoot 'perf-bench.ps1'
$dir = [IO.Directory]::CreateTempSubdirectory('perf-bench-')
$child = Start-Process (Join-Path $PSHOME 'pwsh.exe') -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 5'
try {
    $path = Join-Path $dir.FullName 'sample.json'
    $argsForRun = @{
        TargetPid=$child.Id; Build='fixture'; Scene='S4'; Case='test'; Variant='A'; Round=1
        Seconds=1; IntervalSeconds=0.25; Output=$path; Metrics=@{ FirstFrameMs=11 }
    }
    $null = & $bench @argsForRun
    $data = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    if (!$data.Valid -or $data.Samples.Count -lt 2 -or $data.StandardDuration -or
        $null -ne $data.Results.ThreadWakeups -or $data.Results.FirstFrameMs -ne 11 -or
        $null -ne $data.Results.HandlesAt60s -or $data.Results.PrivateMiB -le 0 -or
        [math]::Abs($data.Results.SingleCorePercent*0.6-$data.Results.CpuSecondsPerMinute) -gt 1e-8) {
        throw 'Sample values incorrect'
    }
    try { & $bench @argsForRun; throw 'Overwrote file' } catch {
        if ($_.Exception.Message -notlike 'Output already exists*') { throw }
    }
    $argsForRun.Seconds = 12
    $argsForRun.Output = Join-Path $dir.FullName 'expired.json'
    try { & $bench @argsForRun; throw 'Accepted dead target' } catch {
        if ($_.Exception.Message -notlike 'Target exited*') { throw }
    }
    if ((Get-Content -LiteralPath $argsForRun.Output -Raw | ConvertFrom-Json).Valid) {
        throw 'Invalid sample marked valid'
    }
    try { & $bench -Summarize $argsForRun.Output; throw 'Accepted invalid run' } catch {
        if ($_.Exception.Message -notlike 'Invalid run:*') { throw }
    }

    # Synthetic protocol fixtures, no scored data.
    $data.DiagOffConfirmed = $data.StandardDuration = $true
    $data.Seconds = 660
    $files = foreach ($i in 0..5) {
        $data.Variant = $data.Build = @('A','B')[$i%2]
        $data.Round = ($i -shr 1)+1
        $data.Results.PrivateMiB = @(7,9,3,1,5,6)[$i]
        $data.StartedUtc = [datetime]::UtcNow.AddHours($i).ToString('o')
        $data.EndedUtc = [datetime]::UtcNow.AddHours($i).AddSeconds(660).ToString('o')
        $file = Join-Path $dir.FullName "$i.json"
        [IO.File]::WriteAllText($file, (ConvertTo-Json $data -Depth 6))
        $file
    }
    $summary = @(& $bench -Summarize $files)
    if ($summary.Count -ne 2 -or !$summary[0].PairedProtocol -or
        $summary[0].Distribution.PrivateMiB.Median -ne 5 -or
        $summary[1].Distribution.PrivateMiB.Max -ne 9 -or
        $null -ne $summary[0].Distribution.ThreadWakeups) { throw 'Bad summary' }
    if ((& $bench -Summarize $files[0..3])[0].PairedProtocol) { throw 'Accepted incomplete pairs' }
    'PASS: sampling, missing metrics, overwrite guard, exit invalidation, paired summaries'
}
finally {
    $child.Dispose()
    $dir.Delete($true)
}
