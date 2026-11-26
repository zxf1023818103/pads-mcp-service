param(
    [string]$MsiVersion = "2.0.1.0",
    [string]$OutDir = ""
)
$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $RepoRoot "artifacts\msi" }
$PubDir = Join-Path $RepoRoot "artifacts\publish"

$Dotnet = $null
$UserDotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
if (Test-Path $UserDotnet) { $Dotnet = $UserDotnet }
else {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $Dotnet = $cmd.Source }
}
if (-not $Dotnet) { throw "Cannot locate .NET 8 SDK (dotnet.exe)." }

Push-Location $RepoRoot
try {
    & $Dotnet publish "PadsMcpService.csproj" -c Release -r win-x64 --self-contained true -p:Version=$MsiVersion -p:SatelliteResourceLanguages=en -o $PubDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

    & (Join-Path $RepoRoot "installer\stage-runtimes.ps1") -PublishDir $PubDir

    $pubAbs = (Resolve-Path $PubDir).Path
    & $Dotnet build "installer\PadsMcpService.Installer.wixproj" -c Release -p:PublishDir="$pubAbs" -p:MsiVersion=$MsiVersion -o $OutDir
    if ($LASTEXITCODE -ne 0) { throw "WiX MSI build failed" }

    $msi = Get-ChildItem $OutDir -Filter "*.msi" | Select-Object -First 1
    $hash = (Get-FileHash $msi.FullName -Algorithm SHA256).Hash
    "$hash  $($msi.Name)" | Set-Content -Path "$($msi.FullName).sha256" -Encoding ASCII
    Write-Host "[OK] Built self-contained MSI (with .NET 8 + VC++ x64 CRT): $($msi.FullName) ($([math]::Round($msi.Length/1MB,2)) MB)" -ForegroundColor Green
}
finally {
    Pop-Location
}
