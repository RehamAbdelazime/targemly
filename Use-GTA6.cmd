@echo off
setlocal
cd /d "%~dp0"
if not exist "prompts" mkdir "prompts"
>"prompts\active-game.txt" echo GTA 6
echo Active translation game is now GTA 6.
echo Verified GTA 6 subtitles will be checked before Gemini.
pause
