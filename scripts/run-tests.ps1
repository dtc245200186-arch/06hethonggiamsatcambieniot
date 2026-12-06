param([switch]$KeepServices)

$ErrorActionPreference = 'Stop'
$base = 'http://localhost:5277'
$root = Split-Path -Parent $PSScriptRoot
$logDir = Join-Path $root '.runlogs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$started = [System.Collections.Generic.List[int]]::new()
$dashboard = $null

function Start-ServiceProcess([string]$project, [string]$name, [string[]]$extraArgs = @()) {
    $out = Join-Path $logDir "$name.log"
    $err = Join-Path $logDir "$name.err"
    $runArgs = @('run', '--project', "src/$project", '--no-launch-profile') + $extraArgs
    $p = Start-Process -FilePath 'dotnet' -ArgumentList $runArgs -WorkingDirectory $root `
        -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $err -PassThru
    $started.Add($p.Id)
    Write-Host "Started $project (PID $($p.Id)); logs: $out"
}

function Get-Response([string]$method, [string]$uri, $body = $null) {
    try {
        $requestArgs = @{ Method = $method; Uri = $uri; UseBasicParsing = $true; TimeoutSec = 15 }
        if ($null -ne $body) {
            $requestArgs.ContentType = 'application/json'
            $requestArgs.Body = $body | ConvertTo-Json -Compress
        }
        $r = Invoke-WebRequest @requestArgs
        return [pscustomobject]@{ Status = [int]$r.StatusCode; Body = $r.Content }
    }
    catch {
        $response = $_.Exception.Response
        if ($null -eq $response) {
            return [pscustomobject]@{ Status = 'CONNECTION_ERROR'; Body = $_.Exception.Message }
        }
        $reader = [IO.StreamReader]::new($response.GetResponseStream())
        $content = $reader.ReadToEnd()
        $reader.Dispose()
        return [pscustomobject]@{ Status = [int]$response.StatusCode; Body = $content }
    }
}

function Show-Result([string]$label, $result) {
    Write-Host "$label HTTP $($result.Status)"
    Write-Host $result.Body
}

function Stop-ProcessTree([int]$processId) {
    try {
        $processes = @(Get-CimInstance Win32_Process -ErrorAction Stop)
        $pending = [System.Collections.Generic.Stack[int]]::new()
        $ids = [System.Collections.Generic.HashSet[int]]::new()
        $pending.Push($processId)
        while ($pending.Count -gt 0) {
            $current = $pending.Pop()
            if (-not $ids.Add($current)) { continue }
            foreach ($child in $processes | Where-Object { $_.ParentProcessId -eq $current }) {
                $pending.Push([int]$child.ProcessId)
            }
        }
        foreach ($id in $ids) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
    }
    catch { Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue }
}

function Send-Reading([string]$sensorId, [double]$value) {
    return Get-Response 'Post' "$base/sensors/$sensorId/readings" `
        @{ value = $value; recordedAt = [DateTime]::UtcNow.ToString('o') }
}

function Wait-Reading([string]$sensorId, [string]$correlationId) {
    for ($i = 0; $i -lt 20; $i++) {
        $r = Get-Response 'Get' "$base/sensors/$sensorId/readings/latest"
        if ($r.Status -eq 200 -and (($r.Body | ConvertFrom-Json).id -eq $correlationId)) { return $r }
        Start-Sleep -Milliseconds 500
    }
    throw "Worker did not persist reading $correlationId within 10 seconds."
}

try {
    Push-Location $root
    docker compose up -d

    $apiReady = $false
    try { $apiReady = (Get-Response 'Get' "$base/health").Status -eq 200 } catch { }
    if (-not $apiReady) { Start-ServiceProcess 'Sensor.Api' 'api' @('--urls', $base) }

    $notificationReady = $false
    try { $notificationReady = (Get-Response 'Get' 'http://localhost:5062/health').Status -eq 200 } catch { }
    if (-not $notificationReady) { Start-ServiceProcess 'Notification.Service' 'notification' @('--urls', 'http://localhost:5062') }

    $workerRunning = $false
    try {
        $workerRunning = @(Get-CimInstance Win32_Process -Filter "name = 'dotnet.exe'" -ErrorAction Stop |
            Where-Object { $_.CommandLine -match 'Monitor\.Worker' }).Count -gt 0
    } catch { }
    if (-not $workerRunning) { Start-ServiceProcess 'Monitor.Worker' 'worker' }

    $ready = $false
    for ($i = 0; $i -lt 60; $i++) {
        if ((Get-Response 'Get' "$base/health").Status -eq 200) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'Sensor.Api did not become healthy.' }
    Start-Sleep -Seconds 3

    $sensorResult = Get-Response 'Post' "$base/sensors" `
        @{ name = "TN-Lab-$([Guid]::NewGuid().ToString('N').Substring(0,6))"; type = 'Temperature'; location = 'Lab A'; minThreshold = 15; maxThreshold = 35 }
    Show-Result 'TN1 create sensor' $sensorResult
    if ($sensorResult.Status -ne 201) { throw 'TN1 sensor creation failed.' }
    $sensor = $sensorResult.Body | ConvertFrom-Json
    $id = $sensor.id

    $dashboardLog = Join-Path $logDir 'dashboard-test.log'
    Remove-Item -LiteralPath $dashboardLog -Force -ErrorAction SilentlyContinue
    $dashboardInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $dashboardInfo.FileName = 'dotnet'
    $dashboardInfo.Arguments = 'run --project src/Dashboard.Client --no-launch-profile'
    $dashboardInfo.WorkingDirectory = $root
    $dashboardInfo.UseShellExecute = $false
    $dashboardInfo.RedirectStandardInput = $true
    $dashboardInfo.RedirectStandardOutput = $true
    $dashboardInfo.RedirectStandardError = $true
    $dashboard = [System.Diagnostics.Process]::new()
    $dashboard.StartInfo = $dashboardInfo
    $outputHandler = { param($sender, $eventArgs) if ($eventArgs.Data) { [IO.File]::AppendAllText($dashboardLog, $eventArgs.Data + [Environment]::NewLine) } }.GetNewClosure()
    $dashboard.add_OutputDataReceived($outputHandler)
    $dashboard.Start() | Out-Null
    $started.Add($dashboard.Id)
    $dashboard.BeginOutputReadLine()
    $dashboard.BeginErrorReadLine()
    Start-Sleep -Seconds 4
    $dashboard.StandardInput.WriteLine("watch $id")
    Start-Sleep -Seconds 2

    $normal = Send-Reading $id 22.5; Show-Result 'TN1 post normal reading' $normal
    $normalLatest = Wait-Reading $id (($normal.Body | ConvertFrom-Json).correlationId)
    Show-Result 'TN1 latest' $normalLatest

    $warning = Send-Reading $id 36; Show-Result 'TN2 post warning reading' $warning
    $warningLatest = Wait-Reading $id (($warning.Body | ConvertFrom-Json).correlationId)
    Show-Result 'TN2 latest' $warningLatest

    $from = [DateTime]::UtcNow.AddMinutes(-1).ToString('o')
    $normal2 = Send-Reading $id 27; Show-Result 'TN3 post normal history reading' $normal2
    Wait-Reading $id (($normal2.Body | ConvertFrom-Json).correlationId) | Out-Null
    $critical = Send-Reading $id 42.5; Show-Result 'TN3 post critical reading' $critical
    Wait-Reading $id (($critical.Body | ConvertFrom-Json).correlationId) | Out-Null
    $to = [DateTime]::UtcNow.AddMinutes(1).ToString('o')
    $latest = Get-Response 'Get' "$base/sensors/$id/readings/latest"
    $historyUri = "$base/sensors/$id/readings?from=$([uri]::EscapeDataString($from))&to=$([uri]::EscapeDataString($to))"
    $history = Get-Response 'Get' $historyUri
    Show-Result 'TN3 latest' $latest
    Show-Result 'TN3 time range history' $history

    $unknown = [Guid]::NewGuid()
    $unknownResult = Get-Response 'Post' "$base/sensors/$unknown/readings" @{ value = 20 }
    Show-Result 'TN4 unknown sensor' $unknownResult

    Write-Host 'TN4 broker interruption: stopping RabbitMQ briefly.'
    docker compose stop rabbitmq
    try {
        Start-Sleep -Seconds 3
        $outage = Send-Reading $id 25
        Show-Result 'TN4 reading while RabbitMQ is stopped' $outage
    }
    finally {
        docker compose start rabbitmq
        Start-Sleep -Seconds 5
    }

    foreach ($name in @('worker','notification','api')) {
        $path = Join-Path $logDir "$name.log"
        if (Test-Path $path) {
            Write-Host "--- $name relevant log lines ---"
            Get-Content $path | Select-String 'Consuming|Listening|TN-Lab|Retry|RabbitMQ|Failed|error|Error' | Select-Object -Last 20
        }
    }
    Start-Sleep -Seconds 1
    if (Test-Path $dashboardLog) {
        Write-Host '--- Dashboard SignalR messages ---'
        Get-Content $dashboardLog | Select-String 'Connected|READING|ALERT|Watching'
    }
}
finally {
    if ($null -ne $dashboard -and -not $dashboard.HasExited) {
        try { $dashboard.StandardInput.WriteLine('quit') } catch { }
        if (-not $dashboard.WaitForExit(3000)) { Stop-ProcessTree $dashboard.Id }
        $dashboard.Dispose()
    }
    if (-not $KeepServices) {
        foreach ($processId in $started) { Stop-ProcessTree $processId }
    }
    Pop-Location -ErrorAction SilentlyContinue
}

