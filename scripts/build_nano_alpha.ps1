param(
    [string]$Model = "$env:USERPROFILE\Downloads\Targemly-Nano-Export-Test\Nano-Models\Targemly-Nano-V1-epoch-02-Q4_K_M.gguf",
    [string]$Runtime = "$env:LOCALAPPDATA\Targemly-Nano-Lab\runtime-vulkan",
    [string]$OutputPath = "",
    [string]$Device = "Vulkan0"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputPath) { $OutputPath = Join-Path $root "dist\Targemly-Nano-Alpha" }
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
if (-not (Test-Path -LiteralPath $Model -PathType Leaf)) { throw "Missing trained V1 model: $Model" }
if ((Get-FileHash -LiteralPath $Model -Algorithm SHA256).Hash -ne "E12058621C3BF274A6EB7C9A67B9CAE8A7F33C9C1122BE3ED9FC6FA6EB2334A0") { throw "Unexpected V1 Epoch 2 SHA256" }
$exe = Join-Path $Runtime "llama-server.exe"
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing native runtime: $exe" }
if ($Device -notmatch '^Vulkan[0-9]+$') { throw "Invalid Vulkan device name" }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw ".NET 10 SDK is required on the development PC only." }
if (Test-Path -LiteralPath $OutputPath) { throw "Output folder already exists. Choose a fresh -OutputPath; existing builds are never overwritten." }
& dotnet run --project (Join-Path $root "tests\Targemly.Nano.Smoke\Targemly.Nano.Smoke.csproj") -c Release
if ($LASTEXITCODE -ne 0) { throw "Nano smoke checks failed" }
& dotnet publish (Join-Path $root "src\Targemly.App\Targemly.App.csproj") -c Release -r win-x64 --self-contained true '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:IncludeAllContentForSelfExtract=false' '-p:PublishTrimmed=false' '-p:DebugType=none' '-p:DebugSymbols=false' -o $OutputPath
if ($LASTEXITCODE -ne 0) { throw "Build failed; do not deploy this directory." }
if (-not (Test-Path (Join-Path $OutputPath "Targemly.exe"))) { throw "Missing application executable" }
$nano = Join-Path $OutputPath "nano"
New-Item -ItemType Directory -Path $nano -Force | Out-Null
Copy-Item -LiteralPath $Runtime -Destination (Join-Path $nano "runtime") -Recurse
Copy-Item -LiteralPath $Model -Destination (Join-Path $nano "model.gguf")
if ((Get-FileHash (Join-Path $nano "model.gguf") -Algorithm SHA256).Hash -ne "E12058621C3BF274A6EB7C9A67B9CAE8A7F33C9C1122BE3ED9FC6FA6EB2334A0") { throw "Model copy failed checksum" }
Set-Content -LiteralPath (Join-Path $OutputPath "portable.flag") -Value "Nano Alpha isolated settings" -Encoding ascii
$launcher = @"
@echo off
setlocal
set "TARGEMLY_NANO=1"
set "TARGEMLY_NANO_DEVICE=$Device"
cd /d "%~dp0"
start "" "%~dp0Targemly.exe"
"@
Set-Content -LiteralPath (Join-Path $OutputPath "Start-Nano.cmd") -Value $launcher -Encoding ascii
Write-Host "Alpha folder: $OutputPath"
Write-Host "Close the old Targemly instance, then launch Start-Nano.cmd. Copy this entire folder to the streaming PC."
