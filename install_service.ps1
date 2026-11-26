#Requires -RunAsAdministrator
param(
    [int]$Port = 18765,
    [string]$TargetUserProfile = $env:USERPROFILE
)
$ErrorActionPreference = "Stop"

$Root       = Split-Path -Parent $MyInvocation.MyCommand.Path
$PublishDir = Join-Path $Root "bin\publish"
$BuiltExe   = Join-Path $PublishDir "PadsMcpService.exe"
$DeployBase = "C:\ProgramData\PadsMcp"
$DeployBin  = Join-Path $DeployBase "bin"
$DeployJobs = Join-Path $DeployBase "jobs"
$DeployCaps = Join-Path $DeployBase "captures"
$DeployLogs = Join-Path $DeployBase "logs"
$DeployExe  = Join-Path $DeployBin "PadsMcpService.exe"
$SvcName    = "PadsMcpService"

Write-Host "=== 1. Ensure PadsMcpService (.NET 8 + ModelContextProtocol) is published ===" -ForegroundColor Cyan
if (-not (Test-Path $BuiltExe)) {
    & (Join-Path $Root "build.ps1")
}

Write-Host "=== 2. Stop existing service (if any) & deploy C:\ProgramData\PadsMcp ===" -ForegroundColor Cyan
$existing = Get-Service -Name $SvcName -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Status -ne "Stopped") {
        Stop-Service -Name $SvcName -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }
    sc.exe delete $SvcName | Out-Null
    Start-Sleep -Seconds 1
}

# Stop any leftover interactive host from a previous deployment before overwriting DLLs
Get-Process -Name "PadsMcpService" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force $DeployBin, $DeployJobs, $DeployCaps, $DeployLogs | Out-Null
Copy-Item -Force -Recurse (Join-Path $PublishDir "*") $DeployBin

# Grant Authenticated Users RX on bin\ and Modify on jobs\, captures\, logs\ so the interactive user-session MCP Host runs cleanly
icacls $DeployBin  /grant "*S-1-5-11:(OI)(CI)RX" /T /Q | Out-Null
icacls $DeployJobs /grant "*S-1-5-11:(OI)(CI)M"  /T /Q | Out-Null
icacls $DeployCaps /grant "*S-1-5-11:(OI)(CI)M"  /T /Q | Out-Null
icacls $DeployLogs /grant "*S-1-5-11:(OI)(CI)M"  /T /Q | Out-Null

Write-Host "=== 3. Register & Start Windows Service ($SvcName as LocalSystem) ===" -ForegroundColor Cyan
$binCmd = "`"$DeployExe`" --port $Port"
sc.exe create $SvcName binPath= $binCmd start= auto obj= LocalSystem DisplayName= "PADS Automation MCP Service" | Out-Null
sc.exe description $SvcName "Session 0 Windows Service supervising an interactive-session ModelContextProtocol (.NET 8) server with a dedicated COM STA thread (CoInitializeEx + Queue + Future) for PADS Layout / Designer." | Out-Null
sc.exe failure $SvcName reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null

Start-Service -Name $SvcName
$svc = Get-Service -Name $SvcName
Write-Host "[OK] Service $($svc.Name) Status = $($svc.Status)" -ForegroundColor Green

Write-Host "=== 4. Register pads-mcp in Antigravity mcp_config.json ===" -ForegroundColor Cyan
$mcpDir  = Join-Path $TargetUserProfile ".gemini\config"
$mcpFile = Join-Path $mcpDir "mcp_config.json"
if (-not (Test-Path $mcpDir)) { New-Item -ItemType Directory -Force $mcpDir | Out-Null }

$cfg = @{ mcpServers = @{} }
if (Test-Path $mcpFile) {
    $raw = Get-Content $mcpFile -Raw -ErrorAction SilentlyContinue
    if ($raw -and $raw.Trim().Length -gt 0) {
        try {
            $parsed = $raw | ConvertFrom-Json
            if ($parsed.mcpServers) {
                $parsed.mcpServers.PSObject.Properties | ForEach-Object {
                    $cfg.mcpServers[$_.Name] = $_.Value
                }
            }
        } catch {}
    }
}
$cfg.mcpServers["pads-mcp"] = @{ url = "http://127.0.0.1:$Port/mcp" }
$cfg | ConvertTo-Json -Depth 6 | Set-Content -Path $mcpFile -Encoding UTF8
Write-Host "[OK] Updated $mcpFile" -ForegroundColor Green

Write-Host "=== 5. Wait for Interactive-Session MCP Host (/health) & Verify pads_status ===" -ForegroundColor Cyan
$health = $null
for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep -Milliseconds 500
    try {
        $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -Method Get -TimeoutSec 2
        if ($health.status -eq "ok") { break }
    } catch {}
}
if (-not $health -or $health.status -ne "ok") {
    throw "MCP Host did not come online on http://127.0.0.1:$Port/health. Check C:\ProgramData\PadsMcp\logs\supervisor.log"
}
Write-Host ("Health: " + ($health | ConvertTo-Json -Compress)) -ForegroundColor Green

$headers = @{ Accept = "application/json, text/event-stream" }
$rpcBody = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"pads_status","arguments":{}}}'
$respRaw = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/mcp" -Method Post -ContentType "application/json" -Headers $headers -Body $rpcBody -TimeoutSec 25
Write-Host ("Live pads_status response: " + $respRaw.Content) -ForegroundColor Green
Write-Host "`nAll done! Restart or reload MCP servers in Antigravity to activate pads-mcp tools." -ForegroundColor Yellow
