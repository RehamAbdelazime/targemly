@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title Targemly - Windows Portable Builder
echo =======================================
echo Targemly 1.1.1 - Windows x64 Portable
 echo =======================================
echo.
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\build_portable.ps1" -RequireNano -PickExistingNano
set "RESULT=%ERRORLEVEL%"
if not "%RESULT%"=="0" (echo [FAILED] Check build.log for details.) else (echo [SUCCESS] Open the dist folder.)
pause
exit /b %RESULT%
