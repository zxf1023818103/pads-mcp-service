param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir
)
$ErrorActionPreference = "Stop"

if (-not (Test-Path $PublishDir)) {
    throw "Publish directory not found: $PublishDir"
}
$pubFull = (Resolve-Path $PublishDir).Path

Write-Host "=== 1. Verify Self-Contained .NET 8 Runtime in $pubFull ===" -ForegroundColor Cyan
$requiredDotNet = @(
    "coreclr.dll",
    "hostfxr.dll",
    "hostpolicy.dll",
    "System.Private.CoreLib.dll",
    "Microsoft.AspNetCore.dll",
    "UIAutomationClient.dll",
    "wpfgfx_cor3.dll"
)
foreach ($dll in $requiredDotNet) {
    $fp = Join-Path $pubFull $dll
    if (-not (Test-Path $fp)) {
        throw "Missing required self-contained .NET 8 runtime file: $dll (did you publish with --self-contained true?)"
    }
    $ver = (Get-Item $fp).VersionInfo.FileVersion
    Write-Host "  [OK] .NET Runtime: $dll (v$ver)" -ForegroundColor Green
}

Write-Host "=== 2. Stage App-Local Visual C++ x64 CRT Runtime DLLs ===" -ForegroundColor Cyan
$crtDir = $null

# Prefer official Visual Studio Redist CRT folder via vswhere
$vswhere = "C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe"
$vsRoots = @()
if (Test-Path $vswhere) {
    $found = & $vswhere -all -prerelease -property installationPath 2>$null
    if ($found) { $vsRoots += @($found) }
}
foreach ($fallbackRoot in @("C:\Program Files\Microsoft Visual Studio", "C:\Program Files (x86)\Microsoft Visual Studio")) {
    if (Test-Path $fallbackRoot) { $vsRoots += $fallbackRoot }
}

$crtCandidates = @()
foreach ($root in ($vsRoots | Select-Object -Unique)) {
    $dirs = Get-ChildItem -Path $root -Recurse -Directory -Filter "Microsoft.VC14*.CRT" -ErrorAction SilentlyContinue |
        Where-Object {
            $_.FullName -match "\\x64\\" -and
            $_.FullName -notmatch "\\onecore\\" -and
            $_.FullName -notmatch "\\debug_nonredist\\" -and
            $_.FullName -notmatch "\\arm64\\"
        }
    if ($dirs) { $crtCandidates += $dirs }
}

if ($crtCandidates.Count -gt 0) {
    # Pick the newest MSVC redist version folder
    $crtDir = ($crtCandidates | Sort-Object FullName -Descending | Select-Object -First 1).FullName
    Write-Host "  Found Visual Studio VC++ x64 CRT Redist: $crtDir" -ForegroundColor Cyan
    $copied = 0
    foreach ($f in (Get-ChildItem -Path $crtDir -Filter "*.dll")) {
        $dst = Join-Path $pubFull $f.Name
        Copy-Item -Force $f.FullName $dst
        $ver = (Get-Item $dst).VersionInfo.FileVersion
        Write-Host "  [OK] Bundled VC++ CRT: $($f.Name) (v$ver, $($f.Length) B)" -ForegroundColor Green
        $copied++
    }
    if ($copied -eq 0) { throw "VC++ CRT directory contained no DLLs: $crtDir" }
}
else {
    Write-Host "  Visual Studio VC++ Redist folder not found; falling back to System32 CRT DLLs..." -ForegroundColor Yellow
    $sys32 = Join-Path $env:SystemRoot "System32"
    $fallbackDlls = @(
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "vcruntime140_threads.dll",
        "msvcp140.dll",
        "msvcp140_1.dll",
        "msvcp140_2.dll",
        "msvcp140_atomic_wait.dll",
        "msvcp140_codecvt_ids.dll",
        "concrt140.dll"
    )
    foreach ($name in $fallbackDlls) {
        $src = Join-Path $sys32 $name
        if (Test-Path $src) {
            $dst = Join-Path $pubFull $name
            Copy-Item -Force $src $dst
            $ver = (Get-Item $dst).VersionInfo.FileVersion
            Write-Host "  [OK] Bundled VC++ CRT (System32): $name (v$ver)" -ForegroundColor Green
        }
    }
}

# Hard verification: core VC++ x64 CRT DLLs must be present before MSI packaging
$requiredVc = @("vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll")
foreach ($dll in $requiredVc) {
    if (-not (Test-Path (Join-Path $pubFull $dll))) {
        throw "Missing required VC++ x64 runtime DLL after staging: $dll"
    }
}

Write-Host "=== Runtime Staging Complete (.NET 8 + VC++ x64 CRT verified) ===" -ForegroundColor Green
