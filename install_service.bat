@echo off
setlocal
set "SCRIPT_DIR=%~dp0"
set "USER_PROF=%USERPROFILE%"
echo Requesting Administrator privilege to install PadsMcpService...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell -Verb RunAs -Wait -ArgumentList '-NoProfile -ExecutionPolicy Bypass -NoExit -File \"%SCRIPT_DIR%install_service.ps1\" -TargetUserProfile \"%USER_PROF%\"'"
