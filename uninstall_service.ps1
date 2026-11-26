#Requires -RunAsAdministrator
$ErrorActionPreference = "SilentlyContinue"
$SvcName = "PadsMcpService"
Stop-Service -Name $SvcName -Force
Start-Sleep -Seconds 1
sc.exe delete $SvcName
Remove-Item -Recurse -Force "C:\ProgramData\PadsMcp"
Write-Host "[OK] Uninstalled $SvcName and cleaned C:\ProgramData\PadsMcp." -ForegroundColor Green
