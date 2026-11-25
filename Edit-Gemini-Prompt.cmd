@echo off
setlocal
cd /d "%~dp0"
if not exist "prompts\gemini-system.txt" (
 echo Gemini prompt file not found beside this launcher.
 pause
 exit /b 1
)
start "" notepad.exe "%~dp0prompts\gemini-system.txt"
exit /b 0
