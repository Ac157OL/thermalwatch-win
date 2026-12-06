param(
    [string]$Executable = (Join-Path $PSScriptRoot 'ThermalWatch.exe'),
    [ValidateRange(15, 604800)][int]$Seconds = 60,
    [switch]$Interactive
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) { throw "Missing executable: $Executable" }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
if (Get-Process -Name ThermalWatch -ErrorAction SilentlyContinue) {
    throw 'Exit the running ThermalWatch instance from its tray menu before running this check.'
}
Add-Type -AssemblyName System.Net.Http
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(8)
$work = Join-Path ([IO.Path]::GetTempPath()) ('ThermalWatch-verification-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$reportPath = Join-Path $work 'report.json'
$report = [ordered]@{
    executable = $Executable
    executableSha256 = (Get-FileHash -LiteralPath $Executable -Algorithm SHA256).Hash
    started = [DateTimeOffset]::Now.ToString('O')
    requestedSeconds = $Seconds
    status = 'running'
}
$script:process = $null
$script:token = $null
$script:base = $null

function Request([string]$Path, [string]$Method = 'GET', [int]$Expected = 200, [switch]$WriteToken) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), "$script:base$Path")
    try {
        if ($WriteToken) { $request.Headers.Add('X-Monitor-Token', $script:token) }
        $response = $client.SendAsync($request).GetAwaiter().GetResult()
        try {
            if ([int]$response.StatusCode -ne $Expected) {
                throw "$Method $Path returned $([int]$response.StatusCode), expected $Expected"
            }
            $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        } finally { $response.Dispose() }
    } finally { $request.Dispose() }
}
function Wait-Running {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $state = Request '/api/snapshot' | ConvertFrom-Json
        if ($state.state -eq 'running' -and $state.sensors.Count) { return $state }
        Start-Sleep -Milliseconds 250
    } while ($timer.Elapsed.TotalSeconds -lt 15)
    throw "Collector did not publish a live snapshot: $($state.state)"
}
function Start-Monitor([string]$Profile = $work) {
    $script:token = $null
    $script:process = Start-Process -FilePath $Executable -ArgumentList '--background','--data-dir',('"{0}"' -f $Profile) -WindowStyle Hidden -PassThru
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($script:process.HasExited) { throw "ThermalWatch exited with $($script:process.ExitCode)" }
        $listener = @(Get-NetTCPConnection -State Listen -OwningProcess $script:process.Id -ErrorAction SilentlyContinue)
        if ($listener.Count) { break }
        Start-Sleep -Milliseconds 300
    } while ($timer.Elapsed.TotalSeconds -lt 15)
    if ($listener.Count -ne 1 -or $listener[0].LocalAddress -ne '127.0.0.1') { throw 'Expected exactly one IPv4 loopback listener' }
    $script:base = "http://127.0.0.1:$($listener[0].LocalPort)"
    $html = Request '/'
    $script:token = [regex]::Match($html, 'name="monitor-token" content="([A-F0-9]{64})"').Groups[1].Value
    if (-not $script:token -or $html -match '(?i)(src|href)=["''](?:https?:)?//') { throw 'Local dashboard resources or token are invalid' }
    if (-not (Request '/app.js') -or -not (Request '/style.css')) { throw 'Dashboard resources are empty' }
    Wait-Running
}
function Stop-Monitor {
    $null = Request '/api/stop' -Method POST -Expected 204 -WriteToken
    if (-not $script:process.WaitForExit(15000) -or $script:process.ExitCode -ne 0) { throw 'Monitor did not exit cleanly' }
    $script:process.Dispose()
    $script:process = $null
}
function Save-Report {
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$reportPath.tmp" -Encoding UTF8
    [IO.File]::Copy("$reportPath.tmp", $reportPath, $true)
}

try {
    $first = Start-Monitor
    $duplicate = Start-Process -FilePath $Executable -ArgumentList '--background' -WindowStyle Hidden -PassThru
    try {
        if (-not $duplicate.WaitForExit(5000)) {
            $duplicate.Kill()
            throw 'Second background launch did not hand back to the existing process'
        }
        if ($duplicate.ExitCode -ne 0 -or $script:process.HasExited) { throw 'Unexpected result during second background launch' }
        $report.singleInstance = $true
    } finally { $duplicate.Dispose() }
    $report.machine = $first.machine
    $report.initialCoverage = @($first.sensors | Group-Object category | ForEach-Object {
        [ordered]@{ category = $_.Name; total = $_.Count; available = @($_.Group | Where-Object status -eq available).Count }
    })
    $report.unavailableTemperature = @($first.sensors | Where-Object { $_.type -eq 'temperature' -and $_.status -ne 'available' } |
        Select-Object id, device, name, reason)
    $config = (Request '/api/config' | ConvertFrom-Json)
    $null = Request '/api/pause?value=true' -Method POST -Expected 403
    $sampleFrom = [DateTimeOffset]::Parse($first.time).ToUnixTimeMilliseconds()
    $timeSeen = [Collections.Generic.HashSet[string]]::new()
    $script:process.Refresh()
    $cpuStart = $script:process.TotalProcessorTime.TotalSeconds
    $maxMemory = 0L
    $nextCheckpoint = 0
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $frame = Request '/api/snapshot' | ConvertFrom-Json
        if ($frame.state -ne 'running') { throw "Unexpected collector state: $($frame.state)" }
        $null = $timeSeen.Add([string]$frame.time)
        $script:process.Refresh()
        $maxMemory = [Math]::Max($maxMemory, $script:process.WorkingSet64)
        if ($timer.Elapsed.TotalSeconds -ge $nextCheckpoint) {
            $report.progress = [ordered]@{
                processId = $script:process.Id; seconds = [Math]::Round($timer.Elapsed.TotalSeconds)
                frames = $timeSeen.Count; peakWorkingSetMiB = [Math]::Round($maxMemory / 1MB, 1)
                lastSample = $frame.time
            }
            Save-Report
            $nextCheckpoint += 60
        }
        Start-Sleep -Milliseconds 1800
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    if ($timeSeen.Count -lt [Math]::Max(2, [Math]::Floor($Seconds / ($config.interval + 2)))) {
        throw "Only $($timeSeen.Count) distinct captures observed"
    }
    $script:process.Refresh()
    $report.runtime = [ordered]@{
        seconds = [Math]::Round($timer.Elapsed.TotalSeconds, 2); frames = $timeSeen.Count
        cpuPercent = [Math]::Round(100 * ($script:process.TotalProcessorTime.TotalSeconds - $cpuStart) /
            ($timer.Elapsed.TotalSeconds * [Environment]::ProcessorCount), 3)
        peakWorkingSetMiB = [Math]::Round($maxMemory / 1MB, 1)
    }

    $sensor = $frame.sensors | Where-Object { $_.status -eq 'available' -and $_.type -eq 'temperature' } | Select-Object -First 1
    if (-not $sensor) { $sensor = $frame.sensors | Where-Object status -eq available | Select-Object -First 1 }
    if (-not $sensor) { throw 'No live sensor available for history validation' }
    $encoded = [Uri]::EscapeDataString($sensor.id)
    $to = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    $query = "sensorId=$encoded&from=$sampleFrom&to=$to"
    $history = Request "/api/history?$query" | ConvertFrom-Json
    if ($history.summary.count -lt 2) { throw 'History did not contain repeated samples' }
    $daily = @(Request "/api/history/daily?$query" | ConvertFrom-Json)
    $dailyCount = ($daily | ForEach-Object { $_.summary.count } | Measure-Object -Sum).Sum
    if ($dailyCount -ne $history.summary.count) { throw 'Daily and interval history counts differ' }
    $export = Request "/api/export?$query"
    if ($export -notmatch 'timestamp_utc,min,max,average,valid_samples,quality' -or ($export -split '\r?\n').Count -lt 3) {
        throw 'CSV export is missing its header or samples'
    }
    if ($Interactive) {
        $beforeSleep = Get-Date
        $beforeCapture = [DateTimeOffset]::Parse($frame.time)
        $null = Read-Host 'Use Windows Start > Power > Sleep. Wake this PC and press Enter here'
        $wake = Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Microsoft-Windows-Power-Troubleshooter'; Id = 1; StartTime = $beforeSleep } -MaxEvents 1 -ErrorAction SilentlyContinue
        if (-not $wake) { throw 'Windows System log has no physical wake event after the test started' }
        $afterSleep = Wait-Running
        if ([DateTimeOffset]::Parse($afterSleep.time) -le $beforeCapture -or
            [DateTimeOffset]::Parse($afterSleep.time).LocalDateTime -lt $wake.TimeCreated.AddSeconds(-5)) {
            throw 'The collector did not publish a new sample following physical wake'
        }
        $report.physicalWake = @{ eventRecordId = $wake.RecordId; wakeTime = $wake.TimeCreated.ToString('O'); firstCheckedSample = $afterSleep.time }
        Save-Report
        $null = Read-Host 'Disconnect Ethernet and Wi-Fi, then press Enter to check the local service'
        if (@(Get-NetAdapter -Physical | Where-Object Status -eq 'Up').Count) { throw 'A physical network adapter is still connected' }
        $offline = Wait-Running
        $null = Request '/'
        $null = Request '/app.js'
        $null = Request "/api/history?$query"
        $null = Request "/api/export?$query"
        $report.physicalOffline = @{ sample = $offline.time; dashboard = $true; history = $true; csv = $true }
        Save-Report
        $null = Read-Host 'Reconnect networking if needed and press Enter to finish the remaining local checks'
    }
    $null = Request '/api/pause?value=true' -Method POST -Expected 204 -WriteToken
    $paused = Request '/api/snapshot' | ConvertFrom-Json
    if ($paused.state -ne 'paused' -or $paused.risk -or $paused.active.Count -or
        @($paused.sensors | Where-Object { $null -ne $_.value }).Count) { throw 'Paused frame still exposes live data' }
    $devices = Request '/api/devices' | ConvertFrom-Json
    if (@($devices.coverage | Where-Object { $_.available -or $_.temperatures }).Count) { throw 'Paused device coverage still exposes live counts' }
    $null = Request '/api/pause?value=false' -Method POST -Expected 204 -WriteToken
    $running = Wait-Running
    if ([DateTimeOffset]::Parse($running.time) -le [DateTimeOffset]::Parse($paused.time)) { throw 'Resume reused the paused capture' }
    Stop-Monitor
    $null = Start-Monitor
    $reopened = Request "/api/history?$query" | ConvertFrom-Json
    if ($reopened.summary.count -ne $history.summary.count) { throw 'Historical samples changed after restarting' }
    Stop-Monitor
    $report.history = [ordered]@{ sensor = $sensor.id; samples = $history.summary.count; csv = $true; daily = $true; restart = $true }

    $damaged = Join-Path $work 'corrupt-profile'
    New-Item -ItemType Directory -Path $damaged | Out-Null
    $faultPath = Join-Path $damaged 'history.db'
    [IO.File]::WriteAllText($faultPath, 'Invalid SQLite header written by the verification script.')
    $originalHash = (Get-FileHash -LiteralPath $faultPath -Algorithm SHA256).Hash
    $null = Start-Monitor -Profile $damaged
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $live = Request '/api/snapshot' | ConvertFrom-Json
        if ($live.historyIssue) { break }
        Start-Sleep -Milliseconds 250
    } while ($timer.Elapsed.TotalSeconds -lt 5)
    if ($live.state -ne 'running' -or -not $live.historyIssue) { throw 'Damaged history should produce an explicit status alongside live data' }
    $null = Request '/api/history/sensors' -Expected 503
    if ((Get-FileHash -LiteralPath $faultPath -Algorithm SHA256).Hash -ne $originalHash) {
        throw 'Collector modified the original corrupt database'
    }
    Move-Item -LiteralPath $faultPath -Destination ($faultPath + '.retained')
    $timer.Restart()
    $newRecords = @()
    do {
        $live = Request '/api/snapshot' | ConvertFrom-Json
        if (-not $live.historyIssue) {
            $newRecords = @(Request '/api/history/sensors' | ConvertFrom-Json)
            if ($newRecords.Count) { break }
        }
        Start-Sleep -Milliseconds 500
    } while ($timer.Elapsed.TotalSeconds -lt 24)
    if ($live.state -ne 'running' -or $live.historyIssue -or -not $newRecords.Count) { throw 'Collector did not resume writing when the history path became usable' }
    Stop-Monitor
    $report.corruptHistory = [ordered]@{ live = $true; historyReturns503 = $true; originalPreserved = $true; resumedWrites = $true }
    $report.passed = $true
    $report.status = 'passed'
} catch {
    $report.passed = $false
    $report.status = 'failed'
    $report.error = $_.Exception.Message
    throw
} finally {
    if ($script:process) {
        if (-not $script:process.HasExited) {
            try { Stop-Monitor } catch {
                if ($script:process -and -not $script:process.HasExited) { $script:process.Kill() }
            }
        }
        if ($script:process) { $script:process.Dispose() }
    }
    $client.Dispose()
    $report.finished = [DateTimeOffset]::Now.ToString('O')
    Save-Report
    Write-Host "Verification report: $reportPath"
}
