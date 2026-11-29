param([string]$Target)
$ErrorActionPreference = 'Stop'
$stage = $null
$backup = $null
$oldMoved = $false
$newMoved = $false
# Never follow junctions/symlinks when cloning an installation that contains
# private data. Walk one directory level at a time before any copy or rename.
function Assert-NoReparsePoints([string]$Root) {
    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $current = Get-Item -LiteralPath ($pending.Pop()) -Force
        if (($current.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Update refused: symbolic link or junction in installation tree.'
        }
        if ($current.PSIsContainer) {
            foreach ($child in Get-ChildItem -LiteralPath $current.FullName -Force) {
                if (($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw 'Update refused: symbolic link or junction in installation tree.'
                }
                if ($child.PSIsContainer) { $pending.Push($child.FullName) }
            }
        }
    }
}
try {
    $source = (Resolve-Path -LiteralPath $PSScriptRoot).ProviderPath
    if (-not (Test-Path -LiteralPath (Join-Path $source 'Targemly.exe') -PathType Leaf)) {
        throw 'Run this updater from the BUILT portable folder.'
    }
    if ([string]::IsNullOrWhiteSpace($Target)) {
        Add-Type -AssemblyName System.Windows.Forms
        $picker = New-Object System.Windows.Forms.OpenFileDialog
        $picker.Title = 'Choose the EXE from your existing Targemly or previous version'
        $picker.Filter = 'Targemly and previous versions|Targemly.exe;GameTranslatorArabicNova.exe'
        if ($picker.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { throw 'Cancelled: no files changed.' }
        $Target = $picker.FileName
    }
    $Target = $Target.Trim('"')
    if (Test-Path -LiteralPath $Target -PathType Leaf) {
        $Target = Split-Path -Parent (Resolve-Path -LiteralPath $Target).ProviderPath
    }
    if (-not (Test-Path -LiteralPath (Join-Path $Target 'GameTranslatorArabicNova.exe') -PathType Leaf) -and
        -not (Test-Path -LiteralPath (Join-Path $Target 'Targemly.exe') -PathType Leaf)) {
        throw 'Select the OLD installed/portable app folder or its EXE.'
    }
    $Target = (Resolve-Path -LiteralPath $Target).ProviderPath
    if ($source.TrimEnd('\') -eq $Target.TrimEnd('\')) { throw 'Source and target folders are the same.' }
    # Disallow nesting: cloning a parent of the published output could recursively
    # include staging/output directories and overwrite the wrong installation.
    if ($source.StartsWith($Target.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or
        $Target.StartsWith($source.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Source and target must be separate folders, not nested.'
    }
    if ((Get-Process GameTranslatorArabicNova -ErrorAction SilentlyContinue) -or (Get-Process Targemly -ErrorAction SilentlyContinue)) {
        throw 'Close Targemly / Targemly completely before updating.'
    }
    Assert-NoReparsePoints $source
    Assert-NoReparsePoints $Target
    $parent = Split-Path -Parent $Target
    $leaf = Split-Path -Leaf $Target
    $unique = [Guid]::NewGuid().ToString('N')
    # Same-volume sibling directories make the two final rename operations atomic.
    $stage = Join-Path $parent ('.' + $leaf + '.stage-' + $unique)
    $backup = Join-Path $parent ($leaf + '.backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + $unique.Substring(0, 6))
    New-Item -ItemType Directory -Path $stage -Force | Out-Null

    Write-Host '[1/4] Cloning the previous working folder (including data, cache, history and prompts)...'
    foreach ($item in Get-ChildItem -LiteralPath $Target -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $stage -Force -Recurse
    }

    Write-Host '[2/4] Applying new program files ONLY to the staged copy...'
    $skip = @('portable.flag', 'data', 'prompts', 'packs', 'updates', 'out', 'dist')
    foreach ($item in Get-ChildItem -LiteralPath $source -Force) {
        if ($item.Name -in $skip) { continue }
        Copy-Item -LiteralPath $item.FullName -Destination $stage -Force -Recurse
    }
    # Do not replace existing editable prompts or character facts. Install only missing
    # templates into the staged folder; user customizations have absolute priority.
    foreach ($dir in @('prompts', 'packs')) {
        $from = Join-Path $source $dir
        $into = Join-Path $stage $dir
        if (-not (Test-Path -LiteralPath $from -PathType Container)) { continue }
        New-Item -ItemType Directory -Path $into -Force | Out-Null
        foreach ($item in Get-ChildItem -LiteralPath $from -File) {
            $dest = Join-Path $into $item.Name
            if (-not (Test-Path -LiteralPath $dest)) { Copy-Item -LiteralPath $item.FullName -Destination $dest }
        }
    }
    $expected = (Get-FileHash -LiteralPath (Join-Path $source 'Targemly.exe') -Algorithm SHA256).Hash
    $actual = (Get-FileHash -LiteralPath (Join-Path $stage 'Targemly.exe') -Algorithm SHA256).Hash
    if ($expected -ne $actual) { throw 'Binary hash mismatch inside staging folder.' }
    foreach ($legacy in @('GameTranslatorArabicNova.exe', 'GameTranslatorArabicNova.deps.json', 'GameTranslatorArabicNova.runtimeconfig.json')) {
        $obsolete = Join-Path $stage $legacy
        if (Test-Path -LiteralPath $obsolete) { Remove-Item -LiteralPath $obsolete -Force }
    }
    foreach ($relative in @('prompts\gemini-system.txt', 'prompts\characters.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $stage $relative) -PathType Leaf)) {
            throw ('Missing required external data in staging: ' + $relative)
        }
    }
    Write-Host '[3/4] Switching sibling folders. Previous working version stays intact in a backup.'
    Move-Item -LiteralPath $Target -Destination $backup -ErrorAction Stop
    $oldMoved = $true
    Move-Item -LiteralPath $stage -Destination $Target -ErrorAction Stop
    $newMoved = $true
    Write-Host '[4/4] SUCCESS: Version switched without overwriting user data.' -ForegroundColor Green
    Write-Host ('Active app:      ' + $Target)
    Write-Host ('Complete backup: ' + $backup)
    Write-Host 'Old cached translations, history, and customized prompts were retained.'
    Write-Host 'No cache database was replaced, modified or merged by this updater.'
    exit 0
}
catch {
    Write-Host ('UPGRADE FAILED: ' + $_.Exception.Message) -ForegroundColor Red
    if ($oldMoved -and -not $newMoved -and $backup -and $Target -and
        (Test-Path -LiteralPath $backup) -and -not (Test-Path -LiteralPath $Target)) {
        try {
            Move-Item -LiteralPath $backup -Destination $Target -ErrorAction Stop
            Write-Host 'The original folder was restored.' -ForegroundColor Yellow
        } catch { Write-Warning ('ROLLBACK FAILED! Original folder remains at: ' + $backup) }
    }
    if ($stage -and (Test-Path -LiteralPath $stage)) {
        Write-Host ('Uncommitted staging folder left for diagnosis: ' + $stage)
    }
    exit 1
}
