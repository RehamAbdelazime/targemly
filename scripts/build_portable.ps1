param(
    [string]$NanoModel = "$env:USERPROFILE\Downloads\Targemly-Nano-Export-Test\Nano-Models\Targemly-Nano-V1-epoch-02-Q4_K_M.gguf",
    [string]$NanoRuntime = "$env:LOCALAPPDATA\Targemly-Nano-Lab\runtime-vulkan",
    [switch]$RequireNano
)
# Resolve the project folder from this script's own location.
# Never pass a CMD path ending with \ before a closing quote as a command-line
# argument: Windows PowerShell can receive an embedded double quote and throw
# "Illegal characters in path" before the error handler/log even starts.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$log = Join-Path $root 'build.log'
$transcriptStarted = $false
$success = $false

try {
    Start-Transcript -Path $log -Force | Out-Null
    $transcriptStarted = $true

    Write-Host '[1/4] Checking requirements...'
    if ($env:OS -ne 'Windows_NT') { throw 'This builder must run on Windows 10/11 x64.' }
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'A 64-bit Windows installation is required.' }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw '.NET 10 SDK is missing. Install the SDK (not just the Runtime) from https://dotnet.microsoft.com/download/dotnet/10.0 and run this CMD again.'
    }
    $sdks = @(& dotnet --list-sdks)
    if ($LASTEXITCODE -ne 0 -or -not (@($sdks | Where-Object { $_ -match '^10\.' }).Count -gt 0)) {
        throw '.NET 10 SDK was not found. Install .NET 10 SDK x64; a .NET 10 Runtime alone is not enough. https://dotnet.microsoft.com/download/dotnet/10.0'
    }

    $project = Join-Path $root 'src\Targemly.App\Targemly.App.csproj'
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
        throw "Application project missing: $project"
    }
    $publish = Join-Path $root 'out\publish'
    $dist = Join-Path $root 'dist'
    $portableName = 'Targemly-Portable-win-x64'
    $portable = Join-Path $dist $portableName
    $zip = Join-Path $dist ($portableName + '.zip')

    # Delete previous distributions FIRST; a failed build must not leave a stale ZIP
    # that looks like the new version.
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    if (Test-Path -LiteralPath $portable) {
        # The portable folder can contain live settings, keys and history. Never delete a user's previous run.
        $backup = Join-Path $dist ($portableName + '-previous-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
        Move-Item -LiteralPath $portable -Destination $backup
        Write-Host "Previous portable folder preserved: $backup"
    }
    if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }

    Write-Host '[2/4] Restoring only the application dependencies...'
    # Restoring the whole solution used to pull in the test toolchain and could block
    # release packaging even when the application itself was fine.
    & dotnet restore $project -r win-x64 '-p:Configuration=Release'
    if ($LASTEXITCODE -ne 0) { throw 'NuGet restore failed. See the dotnet error above and build.log. Check network access to nuget.org.' }

    Write-Host '[3/4] Publishing self-contained Windows x64 application...'
    & dotnet publish $project -c Release -r win-x64 --self-contained true --no-restore '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:IncludeAllContentForSelfExtract=false' '-p:PublishTrimmed=false' '-p:DebugType=none' '-p:DebugSymbols=false' -o $publish
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed. The compiler error is shown above and in build.log.' }

    foreach ($relative in @('Targemly.exe', 'prompts\gemini-system.txt', 'prompts\gemini-system.default.txt', 'prompts\local-fallback.json', 'prompts\characters.json', 'prompts\active-game.txt', 'Edit-Gemini-Prompt.cmd', 'Use-GTA6.cmd')) {
        if (-not (Test-Path -LiteralPath (Join-Path $publish $relative) -PathType Leaf)) {
            throw "Publish succeeded but required file is missing: $relative"
        }
    }
    Write-Host '[4/4] Packaging clean portable folder and ZIP...'
    New-Item -ItemType Directory -Path $portable -Force | Out-Null
    Copy-Item -Path (Join-Path $publish '*') -Destination $portable -Recurse -Force
    # Data belongs to the person using the app. Never bundle settings, keys, caches or seed phrase packs.
    $private = @(Get-ChildItem -LiteralPath $portable -File -Recurse | Where-Object {
        $_.Name -in @('secure.dat', 'settings.json', 'history.json', 'selected-game.txt', 'altyazi.log', 'hata.log') -or
        $_.Name -match '^(secure\.dat|history\.json|settings\.json)\.' -or
        $_.Name -match '\.(db|sqlite|sqlite3)(-wal|-shm|-journal)?
    })
    if ($private.Count -gt 0) { throw 'Private user data detected in publish output; refusing to distribute it.' }
    Set-Content -LiteralPath (Join-Path $portable 'portable.flag') -Value 'Portable mode enabled' -Encoding Ascii
    New-Item -ItemType Directory -Path (Join-Path $portable 'data') -Force | Out-Null
    # No obsolete EXE/DLL copied: dotnet publish -p:PublishSingleFile bundles managed and native libraries.
    # Prompts and model files are intentionally external.
    Copy-Item -LiteralPath (Join-Path $root 'scripts\Update-Existing-Targemly.ps1') -Destination (Join-Path $portable 'Update-Existing-Targemly.ps1')
    Copy-Item -LiteralPath (Join-Path $root 'scripts\Update-Existing-Targemly.cmd') -Destination (Join-Path $portable 'Update-Existing-Targemly.cmd')
    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination (Join-Path $portable 'README.md')
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $portable 'LICENSE')
    Copy-Item -LiteralPath (Join-Path $root 'NOTICE') -Destination (Join-Path $portable 'NOTICE')
    # Bundle existing local assets on developer builds. CI has no local weights.
    $nanoExe = Join-Path $NanoRuntime 'llama-server.exe'
    if ((Test-Path -LiteralPath $NanoModel -PathType Leaf) -and (Test-Path -LiteralPath $nanoExe -PathType Leaf)) {
        Write-Host 'Bundling Nano Local V1 Epoch 2 from existing files...'
        $expectedNanoHash = 'E12058621C3BF274A6EB7C9A67B9CAE8A7F33C9C1122BE3ED9FC6FA6EB2334A0'
        if ((Get-FileHash -LiteralPath $NanoModel -Algorithm SHA256).Hash -ne $expectedNanoHash) { throw 'Nano model SHA256 does not match the verified baseline.' }
        $nanoDir = Join-Path $portable 'nano'
        New-Item -ItemType Directory -Path $nanoDir | Out-Null
        Copy-Item -LiteralPath $NanoRuntime -Destination (Join-Path $nanoDir 'runtime') -Recurse
        Copy-Item -LiteralPath $NanoModel -Destination (Join-Path $nanoDir 'model.gguf')
        if ((Get-FileHash -LiteralPath (Join-Path $nanoDir 'model.gguf') -Algorithm SHA256).Hash -ne $expectedNanoHash) { throw 'Nano model copy failed checksum.' }
        Set-Content -LiteralPath (Join-Path $nanoDir 'device.txt') -Value 'Vulkan0' -Encoding ascii
        Write-Host 'Nano Local installed in portable build.' -ForegroundColor Green
    } elseif ($RequireNano) {
        throw "Nano assets missing. Model: $NanoModel ; Runtime: $nanoExe"
    } else {
        Write-Warning 'Nano assets not found at default paths. Use Translation > Install from existing files in the app. No cloud fallback.'
    }
    # Refuse accidental old-product binaries or debug symbols in a release.
    if (Test-Path (Join-Path $portable 'GameTranslatorArabicLite.exe')) { throw 'Old product binary found in Targemly release.' }
    Compress-Archive -LiteralPath $portable -DestinationPath $zip -CompressionLevel Optimal -Force
    if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw 'Portable ZIP was not created.' }
    Write-Host ''
    Write-Host 'SUCCESS: Portable app is ready.' -ForegroundColor Green
    Write-Host "Portable folder: $portable"
    Write-Host "Portable ZIP:    $zip"
    Write-Host 'Unzip the archive, then run Targemly.exe. Nano Local is selected by default.'
    Write-Host 'NOTE: This script builds the app. Unit tests and real OBS/OCR validation are separate.'
    $success = $true
}
catch {
    Write-Host ''
    Write-Host ('BUILD FAILED: ' + $_.Exception.Message) -ForegroundColor Red
    Write-Host ('Full diagnostic log: ' + $log)
}
finally {
    if ($transcriptStarted) { Stop-Transcript | Out-Null }
}
if (-not $success) { exit 1 }
exit 0

    })
    if ($private.Count -gt 0) { throw 'Private user data detected in publish output; refusing to distribute it.' }
    Set-Content -LiteralPath (Join-Path $portable 'portable.flag') -Value 'Portable mode enabled' -Encoding Ascii
    New-Item -ItemType Directory -Path (Join-Path $portable 'data') -Force | Out-Null
    # No obsolete EXE/DLL copied: dotnet publish -p:PublishSingleFile bundles managed and native libraries.
    # Prompts and model files are intentionally external.
    Copy-Item -LiteralPath (Join-Path $root 'scripts\Update-Existing-Targemly.ps1') -Destination (Join-Path $portable 'Update-Existing-Targemly.ps1')
    Copy-Item -LiteralPath (Join-Path $root 'scripts\Update-Existing-Targemly.cmd') -Destination (Join-Path $portable 'Update-Existing-Targemly.cmd')
    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination (Join-Path $portable 'README.md')
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $portable 'LICENSE')
    Copy-Item -LiteralPath (Join-Path $root 'NOTICE') -Destination (Join-Path $portable 'NOTICE')
    # Bundle existing local assets on developer builds. CI has no local weights.
    $nanoExe = Join-Path $NanoRuntime 'llama-server.exe'
    if ((Test-Path -LiteralPath $NanoModel -PathType Leaf) -and (Test-Path -LiteralPath $nanoExe -PathType Leaf)) {
        Write-Host 'Bundling Nano Local V1 Epoch 2 from existing files...'
        $expectedNanoHash = 'E12058621C3BF274A6EB7C9A67B9CAE8A7F33C9C1122BE3ED9FC6FA6EB2334A0'
        if ((Get-FileHash -LiteralPath $NanoModel -Algorithm SHA256).Hash -ne $expectedNanoHash) { throw 'Nano model SHA256 does not match the verified baseline.' }
        $nanoDir = Join-Path $portable 'nano'
        New-Item -ItemType Directory -Path $nanoDir | Out-Null
        Copy-Item -LiteralPath $NanoRuntime -Destination (Join-Path $nanoDir 'runtime') -Recurse
        Copy-Item -LiteralPath $NanoModel -Destination (Join-Path $nanoDir 'model.gguf')
        if ((Get-FileHash -LiteralPath (Join-Path $nanoDir 'model.gguf') -Algorithm SHA256).Hash -ne $expectedNanoHash) { throw 'Nano model copy failed checksum.' }
        Set-Content -LiteralPath (Join-Path $nanoDir 'device.txt') -Value 'Vulkan0' -Encoding ascii
        Write-Host 'Nano Local installed in portable build.' -ForegroundColor Green
    } elseif ($RequireNano) {
        throw "Nano assets missing. Model: $NanoModel ; Runtime: $nanoExe"
    } else {
        Write-Warning 'Nano assets not found at default paths. Use Translation > Install from existing files in the app. No cloud fallback.'
    }
    # Refuse accidental old-product binaries or debug symbols in a release.
    if (Test-Path (Join-Path $portable 'GameTranslatorArabicLite.exe')) { throw 'Old product binary found in Targemly release.' }
    Compress-Archive -LiteralPath $portable -DestinationPath $zip -CompressionLevel Optimal -Force
    if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw 'Portable ZIP was not created.' }
    Write-Host ''
    Write-Host 'SUCCESS: Portable app is ready.' -ForegroundColor Green
    Write-Host "Portable folder: $portable"
    Write-Host "Portable ZIP:    $zip"
    Write-Host 'Unzip the archive, then run Targemly.exe. Nano Local is selected by default.'
    Write-Host 'NOTE: This script builds the app. Unit tests and real OBS/OCR validation are separate.'
    $success = $true
}
catch {
    Write-Host ''
    Write-Host ('BUILD FAILED: ' + $_.Exception.Message) -ForegroundColor Red
    Write-Host ('Full diagnostic log: ' + $log)
}
finally {
    if ($transcriptStarted) { Stop-Transcript | Out-Null }
}
if (-not $success) { exit 1 }
exit 0
