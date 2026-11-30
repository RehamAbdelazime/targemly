# Version-pinned release resolution. No credentials are copied between Windows and WSL.
function Test-NanoBundle([string]$Path, $Pin) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    if ((Get-Item -LiteralPath $Path).Length -ne $Pin.size) { return $false }
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Pin.sha256
}

function Expand-VerifiedNanoBundle([string]$Archive, [string]$Destination, $Pin) {
    if (-not (Test-NanoBundle $Archive $Pin)) { throw 'Nano release bundle SHA256 or size mismatch.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    # Only the exact reviewed release archive is extracted, never an unverified download.
    [IO.Compression.ZipFile]::ExtractToDirectory($Archive, $Destination)
    $model = Join-Path $Destination 'nano\model.gguf'
    $runtime = Join-Path $Destination 'nano\runtime'
    $exe = Join-Path $runtime 'llama-server.exe'
    $deviceFile = Join-Path $Destination 'nano\device.txt'
    foreach ($file in @($model, $exe, $deviceFile)) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Incomplete pinned Nano archive: $file" }
    }
    if ((Get-FileHash -LiteralPath $model -Algorithm SHA256).Hash -ne $Pin.modelSha256 -or
        (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne $Pin.runtimeSha256) {
        throw 'Nano model/runtime does not match the approved version.'
    }
    $device = (Get-Content -LiteralPath $deviceFile -Raw).Trim()
    if ($device -notmatch '^Vulkan[0-9]+$') { throw 'Unexpected Nano device configuration.' }
    return @{ Model = $model; Runtime = $runtime; Device = $device }
}

function Resolve-NanoRelease($Pin, [string]$CacheRoot, [string]$Work) {
    New-Item -ItemType Directory -Path $CacheRoot -Force | Out-Null
    New-Item -ItemType Directory -Path $Work -Force | Out-Null
    $cached = Join-Path $CacheRoot $Pin.asset
    $download = Join-Path $Work $Pin.asset
    if (Test-Path -LiteralPath $cached) {
        if (-not (Test-NanoBundle $cached $Pin)) {
            throw "Cached Nano release is invalid. Move this corrupt file away and retry: $cached"
        }
        Write-Host "Using cached Nano release: $($Pin.tag)"
    } else {
        $browserCopy = Join-Path (Join-Path $env:USERPROFILE 'Downloads') $Pin.asset
        if (Test-NanoBundle $browserCopy $Pin) {
            Write-Host 'Reusing verified Nano release from Downloads.'
            Copy-Item -LiteralPath $browserCopy -Destination $download
        }
        # Reuse the exact WSL setup script backup when present. This uses the
        # user's configured default distribution and does not run shell commands
        # assembled from filenames or copy credentials to Windows.
        $wsl = Get-Command wsl.exe -ErrorAction SilentlyContinue
        $linuxWork = $null
        if (-not (Test-NanoBundle $download $Pin) -and $wsl) {
            try {
                $linuxWork = (& wsl.exe --exec wslpath -a -u $Work 2>$null | Out-String).Replace([string][char]0, '').Trim()
                if ($LASTEXITCODE -ne 0 -or -not $linuxWork.StartsWith('/')) { $linuxWork = $null }
                if ($linuxWork) {
                    $homePath = (& wsl.exe --exec printenv HOME 2>$null | Out-String).Replace([string][char]0, '').Trim()
                    if ($LASTEXITCODE -eq 0 -and $homePath.StartsWith('/')) {
                        $candidates = @(& wsl.exe --exec find "$homePath/TargemlyAI-release-assets" -maxdepth 2 -type f -name $Pin.asset 2>$null)
                        foreach ($candidate in $candidates) {
                            $candidate = ([string]$candidate).Replace([string][char]0, '').Trim()
                            if (-not $candidate.StartsWith("$homePath/TargemlyAI-release-assets/")) { continue }
                            & wsl.exe --exec cp -- $candidate "$linuxWork/$($Pin.asset)" 2>$null | Out-Host
                            if ($LASTEXITCODE -eq 0 -and (Test-NanoBundle $download $Pin)) {
                                Write-Host 'Reusing verified Nano release from WSL setup backup.'
                                break
                            }
                        }
                    }
                }
            } catch { Write-Host 'WSL backup unavailable; trying authenticated release download.' }
        }
        if (-not (Test-NanoBundle $download $Pin)) {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
            $gh = Get-Command gh.exe -ErrorAction SilentlyContinue
            if ($gh) {
                Write-Host "Downloading pinned Nano release with Windows GitHub CLI: $($Pin.tag)"
                try {
                    & gh.exe release download $Pin.tag --repo $Pin.repository --pattern $Pin.asset --dir $Work | Out-Host
                } catch { Write-Host 'Windows GitHub CLI download failed.' }
            }
        }
        if (-not (Test-NanoBundle $download $Pin) -and $linuxWork) {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
            Write-Host "Downloading pinned Nano release with WSL GitHub CLI: $($Pin.tag)"
            try {
                & wsl.exe --exec gh release download $Pin.tag --repo $Pin.repository --pattern $Pin.asset --dir $linuxWork | Out-Host
            } catch { Write-Host 'WSL GitHub CLI download failed.' }
        }
        if (-not (Test-NanoBundle $download $Pin)) {
            throw "Cannot obtain verified Nano $($Pin.tag). Sign in to GitHub CLI on Windows or default WSL, or download https://github.com/$($Pin.repository)/releases/download/$($Pin.tag)/$($Pin.asset) into Downloads. Previous output was not changed."
        }
        # Never overwrite a cached release. A concurrent build may have populated it.
        if (-not (Test-Path -LiteralPath $cached)) { Move-Item -LiteralPath $download -Destination $cached }
        if (-not (Test-NanoBundle $cached $Pin)) { throw 'Nano cache integrity check failed.' }
        Write-Host "Verified Nano release cached: $cached"
    }
    return (Expand-VerifiedNanoBundle $cached (Join-Path $Work 'extracted') $Pin)
}
