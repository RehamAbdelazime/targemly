$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\..\scripts\Resolve-NanoRelease.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) ('nano-release-test-' + [Guid]::NewGuid().ToString('N'))
try {
    $cache = Join-Path $root 'cache'
    $source = Join-Path $root 'source'
    New-Item -ItemType Directory -Path (Join-Path $source 'nano\runtime') -Force | Out-Null
    New-Item -ItemType Directory -Path $cache -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $source 'nano\model.gguf') -Value 'fake model' -Encoding Ascii
    Set-Content -LiteralPath (Join-Path $source 'nano\runtime\llama-server.exe') -Value 'fake runtime' -Encoding Ascii
    Set-Content -LiteralPath (Join-Path $source 'nano\device.txt') -Value 'Vulkan0' -Encoding Ascii
    $zip = Join-Path $cache 'fixture.zip'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($source, $zip)
    $pin = [pscustomobject]@{
        asset = 'fixture.zip'; tag = 'test'; size = (Get-Item $zip).Length
        sha256 = (Get-FileHash $zip).Hash
        modelSha256 = (Get-FileHash (Join-Path $source 'nano\model.gguf')).Hash
        runtimeSha256 = (Get-FileHash (Join-Path $source 'nano\runtime\llama-server.exe')).Hash
    }
    $result = Resolve-NanoRelease $pin $cache (Join-Path $root 'first')
    if ($result.Device -ne 'Vulkan0' -or (Get-FileHash $result.Model).Hash -ne $pin.modelSha256) { throw 'Cache resolution failed.' }
    $again = Resolve-NanoRelease $pin $cache (Join-Path $root 'second')
    if ((Get-FileHash (Join-Path $again.Runtime 'llama-server.exe')).Hash -ne $pin.runtimeSha256) { throw 'Second cache resolution failed.' }
    Add-Content -LiteralPath $zip -Value 'corrupt'
    $rejected = $false
    try { Resolve-NanoRelease $pin $cache (Join-Path $root 'bad') | Out-Null }
    catch { if ($_.Exception.Message -like 'Cached Nano release is invalid*') { $rejected = $true } else { throw } }
    if (-not $rejected -or (Test-Path (Join-Path $root 'bad\extracted'))) { throw 'Corrupt cache was not rejected before extraction.' }
    Write-Host 'Nano release cache and integrity checks passed.'
} finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
