<#
.SYNOPSIS
Matched synthetic WPF diagnostics on fresh Windows GitHub Actions runners.
.DESCRIPTION
Builds the same harness source against pinned baseline and candidate checkouts.
Three repetitions of 0/50/1000/5000 offline rows with 64 bounded local PNG
stills, with balanced overall AB/BA ordering. Each observation runs in a fresh process and marker-owned profile.
Supports sharding by -RowCounts (keeping matched AB/BA baseline+candidate pairs on the
same runner per row count) and final aggregation via -AggregateFrom producing the exact
same comparison.json schema.
Default 15-second samples are short CI diagnostics. Set SampleSeconds 300 for
five-minute synthetic samples; neither protocol measures gameplay or normal
app idle, capture, video playback, audio, Narrator, external drag or per-monitor DPI.
#>
[CmdletBinding(DefaultParameterSetName='Run')]
param(
    [Parameter(Mandatory=$true, ParameterSetName='Run')][string]$BaselineCheckout,
    [Parameter(Mandatory=$true, ParameterSetName='Run')][string]$CandidateCheckout,
    [Parameter(Mandatory=$true, ParameterSetName='Aggregate')][string]$AggregateFrom,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [ValidateRange(15,300)][int]$SampleSeconds = 15,
    [Parameter(ParameterSetName='Run')][int[]]$RowCounts = @(0,50,1000,5000)
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$baselineRevision = '49844256bf5f160b4777d0fa057cd79ddcf27eaf'
$allCounts = @(0,50,1000,5000)

function Get-Sequence([int[]]$SelectedCounts, [string]$BaseRev, [string]$CandRev) {
    $seq = @()
    for ($repetition = 1; $repetition -le 3; $repetition++) {
        foreach ($count in $SelectedCounts) {
            $datasetIndex = [Array]::IndexOf($allCounts, $count)
            # Three is odd: per-dataset first-position counts cannot match exactly.
            # Reversing adjacent datasets balances total AB/BA exposure 6:6 across all four datasets.
            $order = if (($repetition + $datasetIndex) % 2 -eq 0) { @('candidate','baseline') } else { @('baseline','candidate') }
            foreach ($variant in $order) {
                $seq += [pscustomobject]@{
                    ordinal=$seq.Count+1; repetition=$repetition; rowCount=$count; variant=$variant
                    revision=$(if ($variant -eq 'baseline') { $BaseRev } else { $CandRev })
                    file=('rep{0}-rows{1}-{2}.json' -f $repetition,$count,$variant)
                }
            }
        }
    }
    return ,$seq
}

function Get-Quantile([double[]]$Values, [double]$Probability) {
    if ($Values.Count -eq 0) { return $null }
    $sorted = @($Values | Sort-Object)
    $index = [Math]::Max(0, [Math]::Min($sorted.Count-1, [Math]::Ceiling($sorted.Count * $Probability)-1))
    return [double]$sorted[$index]
}

function Write-Comparison([string]$Status, [string]$Failure = '') {
    $runs = @()
    $evidenceReadErrors = @()
    foreach ($entry in $sequence) {
        $path = Join-Path $OutputDirectory $entry.file
        if (!(Test-Path -LiteralPath $path)) { continue }
        try { $data = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json }
        catch { $evidenceReadErrors += "$($entry.file): $($_.Exception.Message)"; continue }
        if ($null -eq $data -or !$data.PSObject.Properties['status']) {
            $evidenceReadErrors += "$($entry.file): missing raw result status"
            continue
        }
        $processPath = $path + '.process.json'
        if ($data.status -eq 'passed' -and (Test-Path -LiteralPath $processPath)) {
            $completion = Get-Content -LiteralPath $processPath -Raw | ConvertFrom-Json
            if (!$completion.exited -or $completion.exitCode -ne 0 -or $completion.timedOut -or $completion.terminatedDuringFinally) { continue }
            $data | Add-Member -NotePropertyName repetition -NotePropertyValue $entry.repetition
            $data | Add-Member -NotePropertyName rawFile -NotePropertyValue $entry.file
            $runs += $data
        }
    }
    $comparisons = @()
    $investigations = @()
    foreach ($count in $counts) {
        $base = @($runs | Where-Object { $_.variant -eq 'baseline' -and $_.rowCount -eq $count })
        $candidate = @($runs | Where-Object { $_.variant -eq 'candidate' -and $_.rowCount -eq $count })
        if ($base.Count -ne 3 -or $candidate.Count -ne 3) { continue }
        $baseResources = @($base | ForEach-Object { $_.resources })
        $candidateResources = @($candidate | ForEach-Object { $_.resources })
        $metrics = @(
            @{ name='privateBytes'; unit='bytes'; baseline=@($baseResources.privateBytes); candidate=@($candidateResources.privateBytes) },
            @{ name='workingSetBytes'; unit='bytes'; baseline=@($baseResources.workingSetBytes); candidate=@($candidateResources.workingSetBytes) },
            @{ name='cpuOneCorePercent'; unit='percent-of-one-logical-core'; baseline=@($baseResources.cpuOneCorePercent); candidate=@($candidateResources.cpuOneCorePercent) },
            @{ name='queryKeystrokeToSettled'; unit='milliseconds-including-binding-debounce'; baseline=@($base | ForEach-Object { $_.queryKeystrokeToSettled.milliseconds }); candidate=@($candidate | ForEach-Object { $_.queryKeystrokeToSettled.milliseconds }) },
            @{ name='filterAndLayoutAfterDebounce'; unit='milliseconds'; baseline=@($base | ForEach-Object { $_.filterAndLayoutAfterDebounceMs }); candidate=@($candidate | ForEach-Object { $_.filterAndLayoutAfterDebounceMs }) },
            @{ name='scrollAndLayout'; unit='milliseconds-not-presented-frame-time'; baseline=@($base | ForEach-Object { $_.scrollAndLayoutMs }); candidate=@($candidate | ForEach-Object { $_.scrollAndLayoutMs }) },
            @{ name='scrollAndStillsReady'; unit='milliseconds-including-production-row-PNG-decoding'; baseline=@($base | ForEach-Object { $_.scrollAndStillsReadyMs }); candidate=@($candidate | ForEach-Object { $_.scrollAndStillsReadyMs }) },
            @{ name='layout'; unit='milliseconds'; baseline=@($base | ForEach-Object { $_.layoutMs }); candidate=@($candidate | ForEach-Object { $_.layoutMs }) },
            @{ name='settingsConstructionAndLayout'; unit='milliseconds-no-shell-navigation-or-OS-discovery'; baseline=@($base | ForEach-Object { $_.settingsConstructionAndLayoutMs }); candidate=@($candidate | ForEach-Object { $_.settingsConstructionAndLayoutMs }) }
        )
        $observations = @()
        foreach ($metric in $metrics) {
            $baseMedian = Get-Quantile $metric.baseline .5
            $candidateMedian = Get-Quantile $metric.candidate .5
            $baseP95 = Get-Quantile $metric.baseline .95
            $candidateP95 = Get-Quantile $metric.candidate .95
            $observations += [pscustomobject]@{
                metric=$metric.name; unit=$metric.unit
                baselineSamples=$metric.baseline.Count; candidateSamples=$metric.candidate.Count
                baselineMedian=$baseMedian; candidateMedian=$candidateMedian; medianDelta=$candidateMedian-$baseMedian
                baselineP95=$baseP95; candidateP95=$candidateP95; p95Delta=$candidateP95-$baseP95
            }
            if ($metric.name -eq 'privateBytes' -and $candidateP95-$baseP95 -gt 10MB) {
                $investigations += "Rows ${count}: private-byte p95 delta $([Math]::Round(($candidateP95-$baseP95)/1MB,2)) MiB exceeds the 10 MiB investigation threshold; inspect raw paired runs and repeat before making a performance claim."
            }
        }
        $pairs = @()
        for ($repetition = 1; $repetition -le 3; $repetition++) {
            $baseRun = @($base | Where-Object { $_.repetition -eq $repetition })[0]
            $candidateRun = @($candidate | Where-Object { $_.repetition -eq $repetition })[0]
            $baseP95 = Get-Quantile $baseRun.resources.privateBytes .95
            $candidateP95 = Get-Quantile $candidateRun.resources.privateBytes .95
            $pairs += [pscustomobject]@{
                repetition=$repetition; baselineRawFile=$baseRun.rawFile; candidateRawFile=$candidateRun.rawFile
                baselinePrivateBytesP95=$baseP95; candidatePrivateBytesP95=$candidateP95
                privateBytesP95Delta=$candidateP95-$baseP95
            }
        }
        $comparisons += [pscustomobject]@{
            rowCount=$count; baselineRuns=$base.Count; candidateRuns=$candidate.Count; pairs=$pairs
            baselineMaximumContainers=($base.maximumRealizedContainers | Measure-Object -Maximum).Maximum
            candidateMaximumContainers=($candidate.maximumRealizedContainers | Measure-Object -Maximum).Maximum
            metrics=$observations
        }
    }
    $result = [pscustomobject]@{
        schemaVersion=1; status=$Status; failure=$Failure; evidenceClass=$manifest.evidenceClass
        baselineRevision=$baselineRevision; candidateRevision=$candidateRevision
        completedRuns=$runs.Count; expectedRuns=$sequence.Count; comparisons=$comparisons; investigations=$investigations
        evidenceReadErrors=$evidenceReadErrors
        interpretation='Descriptive same-runner synthetic comparison. Pooled samples are correlated; this is not statistical significance, normal app idle, gameplay FPS or hardware acceptance. Baseline/candidate raw files and run order are retained.'
    }
    $result | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'comparison.json') -Encoding utf8
    foreach ($note in $investigations) { Write-Warning $note }
    return $result
}

function Save-ChildStream([object]$ReadTask, [string]$Path) {
    try {
        if ($null -eq $ReadTask) { 'Stream reader did not initialize.' | Set-Content -LiteralPath $Path -Encoding utf8 }
        elseif ($ReadTask.Wait(5000)) { $ReadTask.GetAwaiter().GetResult() | Set-Content -LiteralPath $Path -Encoding utf8 }
        else { 'Owned child stream did not drain within 5 seconds after termination.' | Set-Content -LiteralPath $Path -Encoding utf8 }
    }
    catch { $_.Exception.ToString() | Set-Content -LiteralPath $Path -Encoding utf8 }
}

if ($PSCmdlet.ParameterSetName -eq 'Aggregate') {
    if ($env:GITHUB_ACTIONS -cne 'true') {
        throw 'Aggregate synthetic WPF benchmark shards inside GitHub Actions.'
    }
    $OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
    if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a fresh output directory; earlier evidence is preserved.' }
    New-Item -ItemType Directory -Path $OutputDirectory | Out-Null

    $counts = $allCounts
    $candidateRevision = ''
    $referenceHarnessFiles = @()
    $referenceHarnessJson = ''
    $shardRunners = [ordered]@{}
    $coveredCounts = [System.Collections.Generic.HashSet[int]]::new()
    $shardErrors = @()

    if (Test-Path -LiteralPath $AggregateFrom) {
        $AggregateFrom = (Resolve-Path -LiteralPath $AggregateFrom).Path
        $shardManifestPaths = @(Get-ChildItem -LiteralPath $AggregateFrom -Filter 'manifest.json' -File -Recurse | Sort-Object FullName)
    }
    else {
        $shardManifestPaths = @()
        $shardErrors += "Shard directory not found: $AggregateFrom"
    }
    foreach ($manifestFile in $shardManifestPaths) {
        $shardDir = $manifestFile.DirectoryName
        $shardManifest = Get-Content -LiteralPath $manifestFile.FullName -Raw | ConvertFrom-Json
        if ($shardManifest.baselineRevision -cne $baselineRevision) {
            $shardErrors += "Shard baselineRevision mismatch in $($manifestFile.FullName)"
        }
        if ([int]$shardManifest.sampleSeconds -ne $SampleSeconds) {
            $shardErrors += "Shard sampleSeconds ($($shardManifest.sampleSeconds)) != expected ($SampleSeconds) in $($manifestFile.FullName)"
        }
        if (-not $candidateRevision) {
            $candidateRevision = [string]$shardManifest.candidateRevision
            $referenceHarnessFiles = @($shardManifest.harnessFiles)
            $referenceHarnessJson = ($referenceHarnessFiles | ConvertTo-Json -Depth 8 -Compress)
        }
        else {
            if ([string]$shardManifest.candidateRevision -cne $candidateRevision) {
                $shardErrors += "Shard candidateRevision mismatch in $($manifestFile.FullName)"
            }
            $shardHarnessJson = (@($shardManifest.harnessFiles) | ConvertTo-Json -Depth 8 -Compress)
            if ($shardHarnessJson -cne $referenceHarnessJson) {
                $shardErrors += "Shard harnessFiles digest mismatch in $($manifestFile.FullName)"
            }
        }
        $shardCounts = @($shardManifest.counts | ForEach-Object { [int]$_ })
        $shardLabel = ($shardCounts -join '-')
        $duplicateShard = $false
        foreach ($c in $shardCounts) {
            if ($allCounts -notcontains $c) {
                $shardErrors += "Unexpected shard rowCount $c in $($manifestFile.FullName)"
            }
            elseif (!$coveredCounts.Add($c)) {
                $shardErrors += "Duplicate shard coverage for rowCount $c"
                $duplicateShard = $true
            }
            else {
                $shardRunners["rows$c"] = [string]$shardManifest.runner
            }
        }
        $shardComparisonPath = Join-Path $shardDir 'comparison.json'
        if (Test-Path -LiteralPath $shardComparisonPath -PathType Leaf) {
            $shardComparison = Get-Content -LiteralPath $shardComparisonPath -Raw | ConvertFrom-Json
            if ($shardComparison.status -cne 'completed') {
                $shardErrors += "Shard rows=$shardLabel incomplete: $($shardComparison.failure)"
            }
        }
        else {
            $shardErrors += "Shard rows=$shardLabel missing comparison.json"
        }
        if (-not $duplicateShard) {
            Copy-Item -LiteralPath $manifestFile.FullName -Destination (Join-Path $OutputDirectory "manifest-rows$shardLabel.json")
            foreach ($logName in @('build-baseline.log', 'build-candidate.log')) {
                $logPath = Join-Path $shardDir $logName
                if (Test-Path -LiteralPath $logPath -PathType Leaf) {
                    $stem = [IO.Path]::GetFileNameWithoutExtension($logName)
                    Copy-Item -LiteralPath $logPath -Destination (Join-Path $OutputDirectory "$stem-rows$shardLabel.log")
                }
            }
        }
        foreach ($obsFile in @(Get-ChildItem -LiteralPath $shardDir -Filter 'rep*-rows*-*' -File | Sort-Object Name)) {
            $dest = Join-Path $OutputDirectory $obsFile.Name
            if (Test-Path -LiteralPath $dest) {
                $shardErrors += "Duplicate raw observation file across shards: $($obsFile.Name)"
                continue
            }
            Copy-Item -LiteralPath $obsFile.FullName -Destination $dest
        }
    }

    $missingCounts = @($allCounts | Where-Object { !$coveredCounts.Contains($_) })
    if ($missingCounts.Count -gt 0) {
        $shardErrors += "Missing benchmark shard(s) for row counts: $($missingCounts -join ', ')"
    }

    $sequence = @(Get-Sequence $counts $baselineRevision $candidateRevision)
    $runnerSummary = (@($shardRunners.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" })) -join '; '
    $manifest = [pscustomobject]@{
        schemaVersion=1; baselineRevision=$baselineRevision; candidateRevision=$candidateRevision
        sampleSeconds=$SampleSeconds; repetitions=3; counts=$counts; sequence=$sequence; harnessFiles=$referenceHarnessFiles
        evidenceClass=$(if ($SampleSeconds -lt 300) { 'synthetic-short-CI-diagnostic' } else { 'synthetic-five-minute-protocol' })
        runner=$runnerSummary; shardRunners=$shardRunners; startedUtc=[DateTimeOffset]::UtcNow.ToString('o')
        order='12 matched pairs sharded by rowCount (matched AB/BA baseline+candidate pairs on the same runner per rowCount); 6 baseline-first and 6 candidate-first overall; odd per-dataset repetitions leave 2:1 first-position exposure'
        quantiles='Nearest-rank empirical quantiles, pooled raw observations within each dataset; no confidence interval or independence claim'
        notes='Same runner and harness sources within each rowCount shard; fresh processes and marker-owned profiles; real synthetic PNG still decoding; no normal-app polling, capture, gameplay, video playback, audio, global hotkeys, registry operations or performance certification. Startup/font/OS cache effects and runner noise remain possible. Memory delta over 10 MiB is an investigation flag, not an automatic performance failure.'
    }
    $manifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'manifest.json') -Encoding utf8

    if ($shardErrors.Count -gt 0) {
        $failure = $shardErrors -join '; '
        $null = Write-Comparison 'incomplete' $failure
        throw "Sharded synthetic WPF diagnostics incomplete: $failure"
    }
    $summary = Write-Comparison 'completed'
    if ($summary.completedRuns -ne $sequence.Count -or @($summary.comparisons).Count -ne $counts.Count) {
        $failure = "Expected $($sequence.Count) completed runs across $($counts.Count) datasets, found $($summary.completedRuns) runs and $(@($summary.comparisons).Count) comparisons."
        $null = Write-Comparison 'incomplete' $failure
        throw $failure
    }
    Write-Host 'Aggregated matched synthetic diagnostics completed. Review comparison.json alongside raw runs; physical and normal-app qualification remain separate.'
    return
}

if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true') {
    throw 'Use a fresh Windows GitHub Actions runner. No existing Flick profile will be replaced.'
}
$counts = @($RowCounts | Select-Object -Unique)
if ($counts.Count -eq 0) { throw 'Specify at least one row count from 0, 50, 1000, 5000.' }
foreach ($count in $counts) {
    if ($allCounts -notcontains $count) { throw "Unsupported row count: $count. Allowed values: 0, 50, 1000, 5000." }
}
$BaselineCheckout = (Resolve-Path -LiteralPath $BaselineCheckout).Path
$CandidateCheckout = (Resolve-Path -LiteralPath $CandidateCheckout).Path
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if ($BaselineCheckout -eq $CandidateCheckout) { throw 'Baseline and candidate need separate checkouts.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a fresh output directory; earlier evidence is preserved.' }
New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
$actualBaseline = (& git -C $BaselineCheckout rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $actualBaseline -ne $baselineRevision) { throw 'Baseline checkout does not match the pinned main revision.' }
$candidateRevision = (& git -C $CandidateCheckout rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0) { throw 'Could not resolve candidate revision.' }
foreach ($checkout in @($BaselineCheckout,$CandidateCheckout)) {
    $dirty = @(& git -C $checkout status --porcelain --untracked-files=normal)
    if ($LASTEXITCODE -ne 0 -or $dirty.Count -ne 0) { throw "Use a clean checkout for exact-revision evidence: $checkout" }
}
$harnessSource = Join-Path $CandidateCheckout 'tools/Flick.UiBenchmark'
$baselineHarness = Join-Path $BaselineCheckout 'tools/Flick.UiBenchmark'
if (Test-Path -LiteralPath $baselineHarness) { throw 'Use a fresh baseline checkout without an existing benchmark harness.' }
New-Item -ItemType Directory -Path $baselineHarness | Out-Null
$harnessFiles = @(Get-ChildItem -LiteralPath $harnessSource -File -Recurse |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | Sort-Object FullName | ForEach-Object {
    $relative = [IO.Path]::GetRelativePath($harnessSource, $_.FullName)
    $destination = Join-Path $baselineHarness $relative
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($destination)) -Force | Out-Null
    Copy-Item -LiteralPath $_.FullName -Destination $destination
    $digest = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    $copiedDigest = (Get-FileHash -LiteralPath (Join-Path $baselineHarness $relative) -Algorithm SHA256).Hash
    if ($digest -ne $copiedDigest) { throw "Harness source differs after copying: $relative" }
    [pscustomobject]@{ path=$relative; sha256=$digest }
})
$sequence = @(Get-Sequence $counts $baselineRevision $candidateRevision)
$manifest = [pscustomobject]@{
    schemaVersion=1; baselineRevision=$baselineRevision; candidateRevision=$candidateRevision
    sampleSeconds=$SampleSeconds; repetitions=3; counts=$counts; sequence=$sequence; harnessFiles=$harnessFiles
    evidenceClass=$(if ($SampleSeconds -lt 300) { 'synthetic-short-CI-diagnostic' } else { 'synthetic-five-minute-protocol' })
    runner=$env:RUNNER_NAME; startedUtc=[DateTimeOffset]::UtcNow.ToString('o')
    order='Matched pairs on one runner per shard; 6 baseline-first and 6 candidate-first overall across 0/50/1000/5000; odd per-dataset repetitions leave 2:1 first-position exposure'
    quantiles='Nearest-rank empirical quantiles, pooled raw observations within each dataset; no confidence interval or independence claim'
    notes='Same runner and harness sources; fresh processes and marker-owned profiles; real synthetic PNG still decoding; no normal-app polling, capture, gameplay, video playback, audio, global hotkeys, registry operations or performance certification. Startup/font/OS cache effects and runner noise remain possible. Memory delta over 10 MiB is an investigation flag, not an automatic performance failure.'
}
$manifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'manifest.json') -Encoding utf8
$buildRoot = Join-Path $env:RUNNER_TEMP ('Flick-UiBenchmark-build-' + [Guid]::NewGuid().ToString('N'))
$checkouts = @{ baseline=$BaselineCheckout; candidate=$CandidateCheckout }
$executables = @{}

try {
    foreach ($variant in @('baseline','candidate')) {
        $project = Join-Path $checkouts[$variant] 'tools/Flick.UiBenchmark/Flick.UiBenchmark.csproj'
        $binary = Join-Path $buildRoot $variant
        $log = Join-Path $OutputDirectory ("build-$variant.log")
        & dotnet build $project -c Release -o $binary -p:TreatWarningsAsErrors=true *> $log
        if ($LASTEXITCODE -ne 0) { throw "Benchmark build failed for $variant; see $log" }
        $executables[$variant] = Join-Path $binary 'Flick.UiBenchmark.dll'
    }
    foreach ($entry in $sequence) {
        $path = Join-Path $OutputDirectory $entry.file
        Write-Host ("Synthetic WPF diagnostic {0}/{1}: {2}, rows {3}, repetition {4}" -f $entry.ordinal,$sequence.Count,$entry.variant,$entry.rowCount,$entry.repetition)
        $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $info.WorkingDirectory = $checkouts[$entry.variant]
        foreach ($argument in @($executables[$entry.variant],$path,$entry.variant,$entry.revision,[string]$entry.rowCount,[string]$SampleSeconds)) {
            $info.ArgumentList.Add($argument)
        }
        $process = [Diagnostics.Process]::Start($info)
        if ($null -eq $process) { throw 'Could not start the owned benchmark child process.' }
        $stdout = $null
        $stderr = $null
        $timedOut = $false
        $terminatedDuringFinally = $false
        $terminationError = ''
        $childClock = [Diagnostics.Stopwatch]::StartNew()
        try {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            if (!$process.WaitForExit(($SampleSeconds+150)*1000)) {
                $timedOut = $true
                throw "Owned benchmark child exceeded its bounded timeout: $($entry.file)"
            }
            if ($process.ExitCode -ne 0) { throw "Synthetic benchmark invariant failed: $($entry.file); inspect raw error, phases and stderr" }
            if (!(Test-Path -LiteralPath $path)) { throw 'Benchmark child returned without raw evidence.' }
        }
        finally {
            # Always preserve the original failure/trace, including timeout paths.
            # Terminate only the child started above, never another app/process.
            try {
                if (!$process.HasExited) {
                    $terminatedDuringFinally = $true
                    $process.Kill($true)
                    $process.WaitForExit(5000) | Out-Null
                }
            }
            catch { $terminationError = $_.Exception.ToString() }
            Save-ChildStream $stdout ($path+'.stdout.log')
            Save-ChildStream $stderr ($path+'.stderr.log')
            $lastCheckpoints = @()
            $checkpointPath = $path + '.phases.jsonl'
            if (Test-Path -LiteralPath $checkpointPath) { $lastCheckpoints = @(Get-Content -LiteralPath $checkpointPath -Tail 3) }
            $exited = $process.HasExited
            [pscustomobject]@{
                childProcessId=$process.Id; exited=$exited; exitCode=$(if ($exited) { $process.ExitCode } else { $null })
                timedOut=$timedOut; terminatedDuringFinally=$terminatedDuringFinally; terminationError=$terminationError
                elapsedSeconds=$childClock.Elapsed.TotalSeconds; lastCheckpoints=$lastCheckpoints
                profilePolicy='Only marker-owned fixtures are deleted by the child; forced-exit leftovers remain on the disposable runner for diagnosis.'
            } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath ($path+'.process.json') -Encoding utf8
            $process.Dispose()
        }
    }
    $null = Write-Comparison 'completed'
    Write-Host 'Matched synthetic diagnostics completed. Review comparison.json alongside raw runs; physical and normal-app qualification remain separate.'
}
catch {
    $null = Write-Comparison 'incomplete' $_.Exception.Message
    throw
}
