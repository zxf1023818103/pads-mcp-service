$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csproj = Join-Path $Root "PadsMcpService.csproj"
$PublishDir = Join-Path $Root "bin\publish"

$Dotnet = $null
$UserDotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
if (Test-Path $UserDotnet) {
    $Dotnet = $UserDotnet
} else {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $Dotnet = $cmd.Source }
}
if (-not $Dotnet) {
    throw "Cannot locate .NET 8 SDK (dotnet.exe). Install .NET 8 SDK or open PadsMcpService.sln in Visual Studio."
}

Write-Host "Building PadsMcpService (.NET 8 + ModelContextProtocol 2.4.0) with: $Dotnet" -ForegroundColor Cyan
Push-Location $Root
try {
    & $Dotnet publish $Csproj -c Release -r win-x64 --no-self-contained -o $PublishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
} finally {
    Pop-Location
}

$Exe = Join-Path $PublishDir "PadsMcpService.exe"
if (-not (Test-Path $Exe)) { throw "Published executable not found at $Exe" }
$fi = Get-Item $Exe
Write-Host "[OK] Published $($fi.FullName) ($($fi.Length) bytes)" -ForegroundColor Green
