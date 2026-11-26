#Requires -RunAsAdministrator
param(
    [Parameter(Mandatory = $true)]
    [string]$MsiPath,
    [string]$LogDir = "."
)
$ErrorActionPreference = "Stop"

if (-not (Test-Path $MsiPath)) { throw "MSI file not found: $MsiPath" }
New-Item -ItemType Directory -Force $LogDir | Out-Null

$msiFull = (Resolve-Path $MsiPath).Path
$installLog = Join-Path (Resolve-Path $LogDir).Path "msi_install.log"
$uninstallLog = Join-Path (Resolve-Path $LogDir).Path "msi_uninstall.log"
$installDir = "C:\Program Files\PadsMcpService"
$installedExe = Join-Path $installDir "PadsMcpService.exe"
$svcName = "PadsMcpService"

Write-Host "=== 1. Silent MSI Install: $msiFull ===" -ForegroundColor Cyan
$pInst = Start-Process -FilePath "msiexec.exe" -ArgumentList "/i `"$msiFull`" /qn /norestart /l*v `"$installLog`"" -Wait -PassThru
if ($pInst.ExitCode -ne 0) {
    Get-Content $installLog -Tail 80 -ErrorAction SilentlyContinue | Write-Output
    throw "msiexec install failed with exit code $($pInst.ExitCode)"
}
Write-Host "[PASS] msiexec /i exited 0" -ForegroundColor Green

try {
    Write-Host "=== 2. Verify Installed Files, Bundled .NET 8 & VC++ CRT Runtimes, and ProgramData ===" -ForegroundColor Cyan
    if (-not (Test-Path $installedExe)) { throw "Installed executable missing: $installedExe" }
    $requiredRuntimes = @(
        "coreclr.dll",
        "hostfxr.dll",
        "hostpolicy.dll",
        "System.Private.CoreLib.dll",
        "Microsoft.AspNetCore.dll",
        "UIAutomationClient.dll",
        "wpfgfx_cor3.dll",
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "msvcp140.dll"
    )
    foreach ($dll in $requiredRuntimes) {
        $p = Join-Path $installDir $dll
        if (-not (Test-Path $p)) { throw "Bundled runtime DLL missing after MSI install: $p" }
        $v = (Get-Item $p).VersionInfo.FileVersion
        Write-Host "  [OK] Installed runtime DLL: $dll (v$v)" -ForegroundColor Green
    }
    foreach ($sub in @("jobs", "captures", "logs")) {
        $d = Join-Path "C:\ProgramData\PadsMcp" $sub
        if (-not (Test-Path $d)) { throw "ProgramData folder missing: $d" }
    }
    Write-Host "[PASS] Installed binary, .NET 8 + VC++ x64 runtimes, and C:\ProgramData\PadsMcp\{jobs,captures,logs} verified" -ForegroundColor Green

    Write-Host "=== 3. Verify Windows Service Registration & Running State ===" -ForegroundColor Cyan
    $svc = $null
    for ($i = 0; $i -lt 20; $i++) {
        $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
        if ($svc -and $svc.Status -eq "Running") { break }
        Start-Sleep -Milliseconds 500
    }
    if (-not $svc) { throw "Windows Service '$svcName' was not registered by MSI!" }
    if ($svc.Status -ne "Running") { throw "Windows Service '$svcName' is $($svc.Status), expected Running!" }
    if ($svc.StartType -ne "Automatic") { throw "Windows Service '$svcName' StartType is $($svc.StartType), expected Automatic!" }
    Write-Host "[PASS] Service '$svcName': Status=$($svc.Status) StartType=$($svc.StartType)" -ForegroundColor Green

    Start-Sleep -Seconds 2
    $supLog = "C:\ProgramData\PadsMcp\logs\supervisor.log"
    if (Test-Path $supLog) {
        Write-Host "[PASS] supervisor.log created:" -ForegroundColor Green
        Get-Content $supLog -Tail 10 | ForEach-Object { Write-Host "  $_" }
    } else {
        Write-Host "[WARN] supervisor.log not yet created (non-blocking)" -ForegroundColor Yellow
    }

    # Verify installed binary runs MCP smoke test cleanly too
    $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    & (Join-Path $scriptDir "verify-mcp.ps1") -ExePath $installedExe -Port 18769
}
finally {
    Write-Host "=== 4. Silent MSI Uninstall ===" -ForegroundColor Cyan
    $pUninst = Start-Process -FilePath "msiexec.exe" -ArgumentList "/x `"$msiFull`" /qn /norestart /l*v `"$uninstallLog`"" -Wait -PassThru
    if ($pUninst.ExitCode -ne 0) {
        Get-Content $uninstallLog -Tail 80 -ErrorAction SilentlyContinue | Write-Output
        throw "msiexec uninstall failed with exit code $($pUninst.ExitCode)"
    }
    Write-Host "[PASS] msiexec /x exited 0" -ForegroundColor Green

    Start-Sleep -Seconds 1
    $leftSvc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($leftSvc) { throw "Service '$svcName' still exists after uninstall (Status=$($leftSvc.Status))" }
    if (Test-Path $installedExe) { throw "Installed binary still exists after uninstall: $installedExe" }
    Write-Host "[PASS] Service and Program Files cleanly removed after uninstall" -ForegroundColor Green
}

Write-Host "=== Full MSI Install / Service / MCP / Uninstall Verification PASSED ===" -ForegroundColor Green
