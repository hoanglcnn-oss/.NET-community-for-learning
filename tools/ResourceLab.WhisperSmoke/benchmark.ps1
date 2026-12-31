param(
    [Parameter(Mandatory = $true)]
    [string] $BaseModelPath,

    [Parameter(Mandatory = $true)]
    [string] $SmallModelPath,

    [Parameter(Mandatory = $true)]
    [string] $AudioDirectory,

    [Parameter(Mandatory = $true)]
    [string] $OutputDirectory,

    [string] $ExecutablePath
)

$ErrorActionPreference = 'Stop'
$invariant = [Globalization.CultureInfo]::InvariantCulture
if ([string]::IsNullOrWhiteSpace($ExecutablePath)) {
    $ExecutablePath = Join-Path $PSScriptRoot 'bin\Release\net10.0\ResourceLab.WhisperSmoke.exe'
}

function Get-MetricSeconds {
    param([string] $Text, [string] $Label)

    $match = [regex]::Match($Text, "(?m)^$([regex]::Escape($Label)):\s*(?<value>[^\r\n]+)\r?$")
    if (-not $match.Success) {
        return $null
    }

    return [TimeSpan]::Parse($match.Groups['value'].Value.Trim(), $invariant).TotalSeconds
}

function Get-MetricNumber {
    param([string] $Text, [string] $Pattern)

    $match = [regex]::Match($Text, $Pattern)
    if (-not $match.Success) {
        return $null
    }

    return [double]::Parse($match.Groups['value'].Value, $invariant)
}

function Get-MetricInteger {
    param([string] $Text, [string] $Pattern)

    $match = [regex]::Match($Text, $Pattern)
    if (-not $match.Success) {
        return $null
    }

    return [int]::Parse($match.Groups['value'].Value, $invariant)
}

function Get-Statistics {
    param([object[]] $Values)

    $numeric = @($Values | Where-Object { $null -ne $_ } | ForEach-Object { [double] $_ })
    if ($numeric.Count -eq 0) {
        return @{ Average = $null; Minimum = $null; Maximum = $null }
    }

    return @{
        Average = ($numeric | Measure-Object -Average).Average
        Minimum = ($numeric | Measure-Object -Minimum).Minimum
        Maximum = ($numeric | Measure-Object -Maximum).Maximum
    }
}

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')).TrimEnd('\')
$outputFullPath = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\')
$repoPrefix = "$repoRoot\"
if ($outputFullPath.Equals($repoRoot, [StringComparison]::OrdinalIgnoreCase) -or
    $outputFullPath.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Benchmark CSV and transcript output must be outside the repository.'
}

$BaseModelPath = (Resolve-Path -LiteralPath $BaseModelPath).Path
$SmallModelPath = (Resolve-Path -LiteralPath $SmallModelPath).Path
$AudioDirectory = (Resolve-Path -LiteralPath $AudioDirectory).Path
$ExecutablePath = (Resolve-Path -LiteralPath $ExecutablePath).Path
foreach ($path in @($BaseModelPath, $SmallModelPath, $AudioDirectory, $ExecutablePath)) {
    if ($path.Contains('"')) {
        throw "Windows process arguments cannot safely contain a quote: $path"
    }
}

$fixtures = @(
    1..5 | ForEach-Object {
        $name = '{0:D2}.wav' -f $_
        $path = Join-Path $AudioDirectory $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Required fixture is missing: $path"
        }
        [pscustomobject]@{ Name = $name; Path = $path }
    }
)
$models = @(
    [pscustomobject]@{ Name = 'Base'; Path = $BaseModelPath },
    [pscustomobject]@{ Name = 'Small'; Path = $SmallModelPath }
)

if (Test-Path -LiteralPath $outputFullPath) {
    if (@(Get-ChildItem -LiteralPath $outputFullPath -Force).Count -ne 0) {
        throw "Output directory must be new or empty: $outputFullPath"
    }
}
else {
    New-Item -ItemType Directory -Force -Path $outputFullPath | Out-Null
}
$transcriptDirectory = Join-Path $outputFullPath 'transcripts'
New-Item -ItemType Directory -Force -Path $transcriptDirectory | Out-Null

$rows = [Collections.Generic.List[object]]::new()
$runNumber = 0
foreach ($fixture in $fixtures) {
    for ($repetition = 1; $repetition -le 3; $repetition++) {
        # Đảo thứ tự model theo lượt để giảm thiên lệch do model nào luôn chạy trước/sau.
        $modelOrder = if (($repetition % 2) -eq 1) { $models } else { @($models[1], $models[0]) }
        foreach ($model in $modelOrder) {
            $runNumber++
            $stem = '{0}-{1}-run{2}' -f $model.Name, $fixture.Name.Replace('.wav', ''), $repetition
            $transcriptPath = Join-Path $transcriptDirectory "$stem.stdout.txt"
            $stderrPath = Join-Path $transcriptDirectory "$stem.stderr.txt"
            $psi = [Diagnostics.ProcessStartInfo]::new()
            $psi.FileName = $ExecutablePath
            $psi.Arguments = ('"{0}" "{1}"' -f $model.Path, $fixture.Path)
            $psi.UseShellExecute = $false
            $psi.CreateNoWindow = $true
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
            $psi.StandardErrorEncoding = [Text.Encoding]::UTF8

            # Mỗi lượt tạo process mới, tránh model/native state của lần trước cộng dồn trong working set.
            $process = [Diagnostics.Process]::new()
            $process.StartInfo = $psi
            $wall = [Diagnostics.Stopwatch]::StartNew()
            $exitCode = -1
            $peakWorkingSetBytes = $null
            $processCpuSeconds = $null
            $stdout = ''
            $stderr = ''
            $status = 'TechnicalFailure'
            $errorText = ''
            try {
                if (-not $process.Start()) {
                    throw 'Process.Start returned false.'
                }
                # Đọc hai pipe đồng thời trước khi wait để stdout/stderr đầy không chặn inference.
                $stdoutTask = $process.StandardOutput.ReadToEndAsync()
                $stderrTask = $process.StandardError.ReadToEndAsync()
                # Process.PeakWorkingSet64 không được cung cấp đáng tin cậy cho handle đã kết thúc ở runtime này.
                # Poll WorkingSet64 trong lúc chạy; đây là sampled peak nên có thể bỏ lỡ spike ngắn giữa hai lần đọc.
                $processFinished = $false
                while (-not $processFinished) {
                    try {
                        # Refresh cập nhật cache Process trước khi lấy WorkingSet64; nếu không có thể đọc số liệu cũ.
                        $process.Refresh()
                        $workingSetBytes = $process.WorkingSet64
                        if ($workingSetBytes -gt 0 -and
                            ($null -eq $peakWorkingSetBytes -or $workingSetBytes -gt $peakWorkingSetBytes)) {
                            $peakWorkingSetBytes = $workingSetBytes
                        }
                    }
                    catch {
                        # Process có thể thoát giữa lần kiểm tra trạng thái và đọc counter; giữ mẫu trước đó.
                    }
                    $processFinished = $process.WaitForExit(25)
                }
                $stdout = $stdoutTask.GetAwaiter().GetResult()
                $stderr = $stderrTask.GetAwaiter().GetResult()
                $exitCode = $process.ExitCode
                # TotalProcessorTime là CPU time tích lũy trên các thread, khác wall stopwatch có thể bị scheduler chờ.
                $processCpuSeconds = $process.TotalProcessorTime.TotalSeconds
                if ($exitCode -eq 0) {
                    $status = 'Success'
                }
                $errorText = $stderr.Trim()
            }
            catch {
                $errorText = $_.Exception.ToString()
                $stderr = $errorText
            }
            finally {
                $wall.Stop()
                $process.Dispose()
            }

            [IO.File]::WriteAllText($transcriptPath, $stdout, [Text.UTF8Encoding]::new($false))
            [IO.File]::WriteAllText($stderrPath, $stderr, [Text.UTF8Encoding]::new($false))

            $durationSeconds = Get-MetricNumber $stdout '(?m)^Input duration:\s*(?<value>[0-9]+(?:\.[0-9]+)?)\s*s\r?$'
            $preparationSeconds = Get-MetricSeconds $stdout 'Audio preparation elapsed'
            $initializationSeconds = Get-MetricSeconds $stdout 'Model initialization elapsed'
            $inferenceSeconds = Get-MetricSeconds $stdout 'Inference elapsed'
            $segmentCount = Get-MetricInteger $stdout '(?m)^Segments:\s*(?<value>[0-9]+)\s*\r?$'
            $rtf = $null
            if ($null -ne $durationSeconds -and $durationSeconds -gt 0 -and $null -ne $inferenceSeconds) {
                # RTF = thời gian inference thực tế / thời lượng audio; < 1 nghĩa là nhanh hơn real-time.
                $rtf = $inferenceSeconds / $durationSeconds
            }
            if ($exitCode -eq 0 -and
                ($null -eq $durationSeconds -or $null -eq $preparationSeconds -or
                 $null -eq $initializationSeconds -or $null -eq $inferenceSeconds -or
                 $null -eq $segmentCount)) {
                $status = 'TechnicalFailure'
                $errorText = 'Process succeeded but required metrics could not be parsed.'
            }
            elseif ($exitCode -eq 0 -and $segmentCount -eq 0) {
                # Chạy xong nhưng không có segment là status riêng, không bị đánh đồng với lỗi kỹ thuật.
                $status = 'Success_NoSegments'
            }

            $rows.Add([pscustomobject]@{
                Model = $model.Name
                Fixture = $fixture.Name
                Repetition = $repetition
                AudioDurationSeconds = $durationSeconds
                AudioPreparationSeconds = $preparationSeconds
                ModelInitializationSeconds = $initializationSeconds
                InferenceSeconds = $inferenceSeconds
                RTF = $rtf
                ProcessWallSeconds = $wall.Elapsed.TotalSeconds
                ProcessCpuSeconds = $processCpuSeconds
                SmokeProcessSampledPeakWorkingSetBytes = $peakWorkingSetBytes
                SegmentCount = $segmentCount
                ExitCode = $exitCode
                Status = $status
                Error = $errorText
                TranscriptPath = $transcriptPath
                StderrPath = $stderrPath
            })
            Write-Host ("[{0}/30] {1} {2} run {3}: {4}; RTF={5}" -f
                $runNumber, $model.Name, $fixture.Name, $repetition, $status,
                $(if ($null -eq $rtf) { 'n/a' } else { $rtf.ToString('F3', $invariant) }))
        }
    }
}

$runsPath = Join-Path $outputFullPath 'runs.csv'
$rows | Export-Csv -LiteralPath $runsPath -NoTypeInformation -Encoding UTF8

$summary = [Collections.Generic.List[object]]::new()
foreach ($group in ($rows | Group-Object Model, Fixture)) {
    $items = @($group.Group)
    $successful = @($items | Where-Object { $_.Status -like 'Success*' })
    $summaryRow = [ordered]@{
        Model = $items[0].Model
        Fixture = $items[0].Fixture
        Runs = $items.Count
        SuccessfulRuns = $successful.Count
        FailedRuns = $items.Count - $successful.Count
    }
    foreach ($metric in @(
        'AudioDurationSeconds',
        'AudioPreparationSeconds',
        'ModelInitializationSeconds',
        'InferenceSeconds',
        'RTF',
        'ProcessWallSeconds',
        'ProcessCpuSeconds',
        'SmokeProcessSampledPeakWorkingSetBytes',
        'SegmentCount'
    )) {
        $stats = Get-Statistics @($successful | ForEach-Object { $_.$metric })
        $summaryRow["${metric}Average"] = $stats.Average
        $summaryRow["${metric}Minimum"] = $stats.Minimum
        $summaryRow["${metric}Maximum"] = $stats.Maximum
    }
    $summary.Add([pscustomobject]$summaryRow)
}

$summaryPath = Join-Path $outputFullPath 'summary.csv'
$summary | Export-Csv -LiteralPath $summaryPath -NoTypeInformation -Encoding UTF8
Write-Host "Per-run CSV: $runsPath"
Write-Host "Summary CSV: $summaryPath"
Write-Host "Raw stdout/transcripts and stderr: $transcriptDirectory"
