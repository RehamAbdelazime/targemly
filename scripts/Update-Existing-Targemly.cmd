@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-Existing-Targemly.ps1" -Target "%~1"
if errorlevel 1 (echo Update failed or cancelled.) else (echo Targemly updated successfully.)
pause
