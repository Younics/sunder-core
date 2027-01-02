# Exercise the same PE and checked Browser files used by unsigned App packaging.
param([Parameter(Mandatory)][string]$Assembly)
$ErrorActionPreference = 'Stop'
$verify = "$PSScriptRoot/../../release/app-desktop.ps1"
$source = "$PSScriptRoot/../../../artifacts/desktop"
$work = [IO.Directory]::CreateTempSubdirectory('sunder-desktop-')
$root = Join-Path $work.FullName 'desktop'

function Assert-Rejected([string]$message) {
    try { & $verify -Root $root -Assembly $Assembly }
    catch {
        if (!$_.Exception.Message.StartsWith($message, [StringComparison]::Ordinal)) { throw }
        return
    }
    throw "Desktop verification missed: $message"
}

try {
    Copy-Item -LiteralPath $source -Destination $root -Recurse -Force
    & $verify -Root $root -Assembly $Assembly
    $env:GITHUB_ACTIONS = 'true'
    $env:SUNDER_DESKTOP_ID = '1-' + ('0' * 64)
    Assert-Rejected 'The Desktop input differs'
    Remove-Item Env:SUNDER_DESKTOP_ID
    Assert-Rejected 'The Desktop input differs'

    # Check the embedded resource comparison independently of the artifact ID.
    Remove-Item Env:GITHUB_ACTIONS
    $script = Join-Path $root 'surface.js'
    [IO.File]::AppendAllText($script, '!')
    Assert-Rejected 'Changed embedded Desktop resource: Desktop/surface.js'
    Remove-Item -LiteralPath $script
    Assert-Rejected 'Unexpected Desktop resource: Desktop/surface.js'
    Copy-Item -LiteralPath "$source/surface.js" -Destination $script
    $extra = Join-Path $root 'service-worker.js'
    [IO.File]::WriteAllText($extra, '!')
    Assert-Rejected 'Missing embedded Desktop resources: Desktop/service-worker.js'
    Remove-Item -LiteralPath $extra

    $duplicate = Join-Path $root '_framework/Sunder.Browser.duplicate.wasm'
    [IO.File]::WriteAllText($duplicate, '!')
    Assert-Rejected 'Expected one Desktop module'
    Remove-Item -LiteralPath $duplicate
    [IO.File]::WriteAllText((Join-Path $root 'index.html'), 'hosted')
    Assert-Rejected 'Wrong Desktop bootstrap: index.html'
    Write-Host 'Desktop artifact and embedded resource rejection checks passed.'
} finally {
    $work.Delete($true)
}
