param(
    [Parameter(Mandatory = $true)]
    [string]$Binary,
    [Parameter(Mandatory = $true)]
    [string]$WorkerBinary,
    [int]$Port = 6969
)

$ErrorActionPreference = 'Stop'
$workDir = Join-Path ([System.IO.Path]::GetTempPath()) ("torrentarr-smoke-" + [guid]::NewGuid().ToString('N'))
$app = Join-Path $workDir 'torrentarr.exe'
$config = Join-Path $workDir 'config.toml'
$database = Join-Path $workDir 'torrentarr.db'
$output = Join-Path $workDir 'torrentarr.log'
$errorOutput = Join-Path $workDir 'torrentarr.err.log'
$process = $null
$stub = $null
$worker = Join-Path $workDir 'torrentarr-workers-windows-x64.exe'
$stubPort = Join-Path $workDir 'arr-port'
$workerPid = $null

New-Item -ItemType Directory -Path $workDir | Out-Null
try {
    Copy-Item -LiteralPath $Binary -Destination $app
    Copy-Item -LiteralPath $WorkerBinary -Destination $worker
    $stubOutput = Join-Path $workDir 'arr-stub.log'
    $stubError = Join-Path $workDir 'arr-stub.err.log'
    $stub = Start-Process -FilePath 'node' -ArgumentList @(('"' + (Join-Path $PSScriptRoot 'smoke-arr.mjs') + '"'), ('"' + $stubPort + '"')) -RedirectStandardOutput $stubOutput -RedirectStandardError $stubError -PassThru
    for ($attempt = 0; $attempt -lt 300 -and -not (Test-Path -LiteralPath $stubPort -PathType Leaf); $attempt++) {
        if ($stub.HasExited) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($stub.HasExited -or -not (Test-Path -LiteralPath $stubPort -PathType Leaf)) {
        $diagnostics = @(Get-Content $stubOutput, $stubError -Raw -ErrorAction SilentlyContinue) -join "`n"
        throw "Arr smoke stub did not publish its listening port. $diagnostics"
    }
    $arrPort = 0
    if (-not [int]::TryParse((Get-Content -LiteralPath $stubPort -Raw).Trim(), [ref]$arrPort) -or $arrPort -lt 1 -or $arrPort -gt 65535) {
        throw 'Arr smoke stub published an invalid port.'
    }
    New-Item -ItemType File -Path $database | Out-Null
    @"
[Settings]
ConfigVersion = "6.14.6"
FFprobeAutoUpdate = false
LoopSleepTimer = 5
FailedCategory = "failed"
RecheckCategory = "recheck"
PingURLS = ["http://127.0.0.1:$arrPort"]

[WebUI]
Host = "127.0.0.1"
Port = $Port
Token = "standalone-smoke-token"
AuthDisabled = true
LocalAuthEnabled = false
OIDCEnabled = false
LiveArr = false
[qBit]
Disabled = true
[Radarr-Smoke]
Managed = true
URI = "http://127.0.0.1:$arrPort"
APIKey = "smoke"
Category = "smoke"
SearchOnly = true
[Radarr-Smoke.Search]
SearchMissing = false
"@ | Set-Content -LiteralPath $config -Encoding utf8

    $oldWorker = $env:TORRENTARR_WORKER_PATH
    Remove-Item Env:TORRENTARR_WORKER_PATH -ErrorAction SilentlyContinue
    $oldConfig = $env:TORRENTARR_CONFIG
    $oldData = $env:TORRENTARR_OVERRIDES_DATA_PATH
    $oldExtract = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
    $env:TORRENTARR_CONFIG = $config
    $env:TORRENTARR_OVERRIDES_DATA_PATH = $workDir
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $workDir 'extract'
    try {
        & $app --repair-database
        if ($LASTEXITCODE -ne 0) { throw "Database repair failed with exit code $LASTEXITCODE" }

        # Model the on-disk pair left by an interrupted Worker-first update.
        $suffix = [guid]::NewGuid().ToString('N')
        $expectedWorker = (Get-FileHash -LiteralPath $worker).Hash
        Move-Item -LiteralPath $worker -Destination "$worker.bak-$suffix"
        [IO.File]::WriteAllText($worker, 'interrupted update smoke marker')
        [IO.File]::WriteAllText("$app.update-pending", (@{
            Suffix = $suffix
            WorkerPath = $worker
            OldHost = (Get-FileHash -LiteralPath $app).Hash
            NewHost = '0' * 64
            OldWorker = $expectedWorker
            NewWorker = (Get-FileHash -LiteralPath $worker).Hash
        } | ConvertTo-Json -Compress))
        [IO.File]::Create("$app.update-lock").Dispose()
        $process = Start-Process -FilePath $app -RedirectStandardOutput $output -RedirectStandardError $errorOutput -PassThru
        $baseUrl = "http://127.0.0.1:$Port"
        $healthy = $false
        for ($attempt = 0; $attempt -lt 60; $attempt++) {
            try {
                $health = Invoke-WebRequest -Uri "$baseUrl/health" -UseBasicParsing
                if ($health.StatusCode -eq 200) { $healthy = $true; break }
            } catch { Start-Sleep -Milliseconds 500 }
        }
        if (-not $healthy) {
            $diagnostics = @(Get-Content $output, $errorOutput -Raw -ErrorAction SilentlyContinue) -join "`n"
            throw "Standalone executable did not become healthy. $diagnostics"
        }

        $health = Invoke-WebRequest -Uri "$baseUrl/health" -UseBasicParsing
        if ($health.Content -notmatch '"healthy"') { throw 'Health endpoint did not report healthy.' }
        if ((Get-FileHash -LiteralPath $worker).Hash -ne $expectedWorker -or (Test-Path -LiteralPath "$app.update-pending")) {
            throw 'Standalone Host did not recover the matching Worker.'
        }
        $recoveryResult = Get-Content -LiteralPath (Join-Path $workDir 'update-result.json') -Raw | ConvertFrom-Json
        if ($recoveryResult.LastResult -ne 'error' -or $recoveryResult.LastError -notmatch 'previous binaries were retained') {
            throw 'Standalone Host did not record the recovered rollback in the smoke data directory.'
        }
        Write-Output 'Standalone Host restored the matching Worker before startup'
        $index = (Invoke-WebRequest -Uri "$baseUrl/ui/" -UseBasicParsing).Content
        if ($index -notmatch '<html') { throw 'Embedded UI did not return HTML.' }
        if ($index -notmatch '<script[^>]*src="((?:\.\/|\/)assets\/[^" ]+\.js)"') { throw 'No hashed WebUI asset found.' }
        $assetPath = $matches[1]
        $documentBase = [Uri]::new([Uri]"$baseUrl/", 'ui/')
        if ($index -match '<base[^>]*href="([^"]+)"') { $documentBase = [Uri]::new([Uri]"$baseUrl/", $matches[1]) }
        $assetUrl = [Uri]::new($documentBase, $assetPath)
        Invoke-WebRequest -Uri $assetUrl.AbsoluteUri -UseBasicParsing | Out-Null
        $openApi = Invoke-WebRequest -Uri "$baseUrl/api/openapi.json" -Headers @{ Authorization = 'Bearer standalone-smoke-token' } -UseBasicParsing
        $null = $openApi.Content | ConvertFrom-Json
        $statusPath = Join-Path $workDir 'workers/Radarr-Smoke.json'
        $status = $null
        for ($attempt = 0; $attempt -lt 60; $attempt++) {
            if (Test-Path $statusPath) {
                $status = Get-Content $statusPath -Raw | ConvertFrom-Json
                # No torrent client is configured, so the torrent loop stays idle and lastSuccess remains unset by design.
                if ($status.torrent -and $status.search.lastSuccess) { break }
            }
            Start-Sleep -Milliseconds 500
        }
        if (-not $status.torrent -or -not $status.search.lastSuccess) { throw 'Worker did not complete both processing loops' }
        if ($status.instance -ne 'Radarr-Smoke' -or $status.pid -eq $process.Id -or -not $status.torrent -or -not $status.search) { throw 'Invalid worker heartbeat' }
        $workerPid = $status.pid
        Invoke-WebRequest -Method Post -Uri "$baseUrl/web/processes/Radarr-Smoke/worker/restart" -UseBasicParsing | Out-Null
        for ($attempt = 0; $attempt -lt 60; $attempt++) {
            $status = Get-Content $statusPath -Raw | ConvertFrom-Json
            if ($status.pid -ne $workerPid -and $status.torrent -and $status.search.lastSuccess) { break }
            Start-Sleep -Milliseconds 500
        }
        if ($status.pid -eq $workerPid -or -not $status.torrent -or -not $status.search.lastSuccess -or (Get-Process -Id $workerPid -ErrorAction SilentlyContinue)) { throw 'Worker restart failed' }
        $workerPid = $status.pid
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit()
        for ($attempt = 0; $attempt -lt 60 -and (Get-Process -Id $workerPid -ErrorAction SilentlyContinue); $attempt++) { Start-Sleep -Milliseconds 500 }
        if (Get-Process -Id $workerPid -ErrorAction SilentlyContinue) { throw 'Worker survived Host shutdown' }
    } finally {
        if ($null -ne $oldWorker) { $env:TORRENTARR_WORKER_PATH = $oldWorker } else { Remove-Item Env:TORRENTARR_WORKER_PATH -ErrorAction SilentlyContinue }
        if ($null -ne $oldData) { $env:TORRENTARR_OVERRIDES_DATA_PATH = $oldData } else { Remove-Item Env:TORRENTARR_OVERRIDES_DATA_PATH -ErrorAction SilentlyContinue }
        if ($null -ne $oldConfig) { $env:TORRENTARR_CONFIG = $oldConfig } else { Remove-Item Env:TORRENTARR_CONFIG -ErrorAction SilentlyContinue }
        if ($null -ne $oldExtract) { $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $oldExtract } else { Remove-Item Env:DOTNET_BUNDLE_EXTRACT_BASE_DIR -ErrorAction SilentlyContinue }
    }
} finally {
    if ($null -ne $process) {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        $process.Dispose()
    }
    if ($null -ne $workerPid) { Stop-Process -Id $workerPid -Force -ErrorAction SilentlyContinue }
    if ($null -ne $stub) { Stop-Process -Id $stub.Id -Force -ErrorAction SilentlyContinue; $stub.Dispose() }
    Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
}
