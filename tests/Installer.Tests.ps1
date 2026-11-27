#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
[xml] $props = Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw
$version = $props.Project.PropertyGroup.Version
$setup = Join-Path $repo "build\Installer\CANDesk-Setup-V$version.exe"
if ([Diagnostics.FileVersionInfo]::GetVersionInfo($setup).ProductVersion -ne $version) {
    throw 'Setup product version does not match CANDesk.'
}

$menu = @('invalid', '0') | & $setup
if ($LASTEXITCODE -ne 0 -or ($menu -join [Environment]::NewLine) -notmatch '(?s)1\. Install.*2\. Modify.*3\. Uninstall.*Enter 0, 1, 2 or 3') {
    throw 'Setup did not show all actions or recover from an invalid selection.'
}

$originalLocalAppData = $env:LOCALAPPDATA
try {
    $env:LOCALAPPDATA = Join-Path $repo ('.artifacts\test-check\setup-preview-' + [guid]::NewGuid().ToString('N'))
    $preview = & $setup install --what-if
    if ($LASTEXITCODE -ne 0 -or ($preview -join [Environment]::NewLine) -notmatch 'Install CANDesk and update' -or
        (Test-Path -LiteralPath $env:LOCALAPPDATA)) {
        throw 'Setup preview did not complete without installing.'
    }
}
finally { $env:LOCALAPPDATA = $originalLocalAppData }

Add-Type -AssemblyName System.IO.Compression
$assembly = [Reflection.Assembly]::LoadFile($setup)
$archive = [IO.Compression.ZipArchive]::new($assembly.GetManifestResourceStream('payload.zip'))
try {
    foreach ($name in @('CANDesk.App.exe', 'CANDesk.App.dll', 'coreclr.dll', 'wpfgfx_cor3.dll')) {
        if (-not $archive.GetEntry($name)) { throw "Missing setup binary: $name" }
    }
}
finally { $archive.Dispose() }

Write-Host 'PASS: setup version, menu, preview and bundled runtime.'
