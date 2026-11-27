#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Install', 'Modify', 'Uninstall')]
    [string] $Action
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs\CANDesk'))
$app = Join-Path $root 'app'
$executable = Join-Path $app 'CANDesk.App.exe'
$inventoryName = '.candesk-setup-files.json'
$inventoryPath = Join-Path $app $inventoryName
$shortcutFolder = Join-Path ([Environment]::GetFolderPath('Programs')) 'CANDesk'
$shortcutPath = Join-Path $shortcutFolder 'CANDesk.lnk'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CANDesk'

function Get-SetupEntries([string] $Base, [string] $Directory) {
    foreach ($entry in Get-ChildItem -LiteralPath $Directory -Force) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unexpected link in the installation: $($entry.FullName)"
        }
        $entry.FullName.Substring($Base.Length + 1)
        if ($entry.PSIsContainer) { Get-SetupEntries $Base $entry.FullName }
    }
}

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$mutex = [Threading.Mutex]::new($false, "Global\CANDesk-Setup-$sid")
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw 'Another CANDesk Setup operation is running.' }

    foreach ($directory in @($root, $app)) {
        if (Test-Path -LiteralPath $directory) {
            $item = Get-Item -LiteralPath $directory -Force
            if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Expected a regular directory: $directory"
            }
        }
    }
    $installed = Test-Path -LiteralPath $inventoryPath -PathType Leaf
    if ($Action -eq 'Install' -and (Test-Path -LiteralPath $app)) {
        if ($installed) { throw 'CANDesk Setup is already installed. Select Modify to update or repair it.' }
        throw "The setup destination is already in use: $app"
    }
    if ($Action -ne 'Install' -and -not $installed) {
        throw 'CANDesk Setup is not installed. Select Install first.'
    }
    if ($installed) {
        $entries = @(Get-SetupEntries $app $app)
        $inventory = Get-Content -LiteralPath $inventoryPath -Raw | ConvertFrom-Json
        $managed = $inventory.Files
        if ('CANDesk.App.exe' -notin $managed -or 'setup.ps1' -notin $managed) {
            throw "Invalid CANDesk Setup inventory: $inventoryPath"
        }
        $unexpected = $entries | Where-Object { $_ -ne $inventoryName -and $_ -notin $managed } | Select-Object -First 1
        if ($unexpected) {
            throw "Move this file or folder out of the setup directory and try again: $(Join-Path $app $unexpected)"
        }
    }

    if (-not $PSCmdlet.ShouldProcess($app, "$Action CANDesk and update its Start menu shortcut and Windows app entry")) { return }
    if (Get-Process -Name CANDesk.App -ErrorAction SilentlyContinue | Where-Object Path -eq $executable) {
        throw 'Close CANDesk before changing the installation.'
    }

    $registered = Test-Path -LiteralPath $uninstallKey
    if ($registered -and (Get-ItemProperty -LiteralPath $uninstallKey).InstallLocation -ne $app) {
        throw 'The Windows app entry is already used by another CANDesk installation.'
    }
    $shell = New-Object -ComObject WScript.Shell
    $shortcutExists = Test-Path -LiteralPath $shortcutPath -PathType Leaf
    $shortcut = $shell.CreateShortcut($shortcutPath)
    if ($shortcutExists -and $shortcut.TargetPath -ne $executable -and
        ($shortcut.WorkingDirectory -ne $app -or [IO.Path]::GetFileName($shortcut.TargetPath) -ne 'CANDesk.App.exe')) {
        throw "The Start menu shortcut is already used: $shortcutPath"
    }

    $stage = Join-Path $root ('.setup-' + [guid]::NewGuid().ToString('N'))
    $payload = Join-Path $stage 'payload'
    $previous = Join-Path $stage 'previous'
    $keepPrevious = $false
    try {
        New-Item -ItemType Directory -Path $stage -Force | Out-Null
        if ($Action -ne 'Uninstall') {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $PSScriptRoot 'payload.zip'), $payload)
            $version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $payload 'CANDesk.App.dll')).ProductVersion.Split('+')[0]
            Copy-Item -LiteralPath $PSCommandPath -Destination $payload
            $files = @(Get-SetupEntries $payload $payload)
            if ('CANDesk.App.exe' -notin $files) { throw 'The package is missing CANDesk.App.exe.' }
            @{ Files = $files } | ConvertTo-Json |
                Set-Content -LiteralPath (Join-Path $payload $inventoryName) -Encoding UTF8
        }

        if ($installed) {
            [IO.Directory]::Move($app, $previous)
            $keepPrevious = $true
        }
        try {
            if ($Action -eq 'Uninstall') {
                if ($shortcutExists) { Remove-Item -LiteralPath $shortcutPath }
                if ($registered) { Remove-Item -LiteralPath $uninstallKey }
            }
            else {
                [IO.Directory]::Move($payload, $app)
                New-Item -ItemType Directory -Path $shortcutFolder -Force | Out-Null
                $shortcut.TargetPath = $executable
                $shortcut.WorkingDirectory = $app
                $shortcut.IconLocation = "$executable,0"
                $shortcut.Save()

                $powerShell = Join-Path $PSHOME 'powershell.exe'
                $uninstallScript = Join-Path $app 'setup.ps1'
                $values = [ordered]@{
                    InstallLocation = $app
                    DisplayName = 'CANDesk'
                    DisplayIcon = '"' + $executable + '",0'
                    UninstallString = '"' + $powerShell + '" -NoProfile -ExecutionPolicy Bypass -File "' + $uninstallScript + '" -Action Uninstall'
                    DisplayVersion = $version
                }
                if (-not $registered) { New-Item -Path $uninstallKey -Force | Out-Null }
                foreach ($name in $values.Keys) {
                    New-ItemProperty -LiteralPath $uninstallKey -Name $name -Value $values[$name] -PropertyType String -Force | Out-Null
                }
                foreach ($name in @('NoModify', 'NoRepair')) {
                    New-ItemProperty -LiteralPath $uninstallKey -Name $name -Value 1 -PropertyType DWord -Force | Out-Null
                }
            }
            $keepPrevious = $false
        }
        catch {
            if ($keepPrevious) {
                if (Test-Path -LiteralPath $app) { [IO.Directory]::Move($app, $payload) }
                [IO.Directory]::Move($previous, $app)
                $keepPrevious = $false
            }
            throw
        }
        Write-Host "CANDesk setup completed ($Action): $app"
    }
    finally {
        if ($keepPrevious) {
            Write-Warning "The previous installation was retained at $previous"
        }
        elseif (Test-Path -LiteralPath $stage -PathType Container) {
            $resolved = (Resolve-Path -LiteralPath $stage).ProviderPath
            if ($resolved -ne $stage -or (Split-Path -Parent $resolved) -ne $root) {
                throw "Unexpected setup staging path: $resolved"
            }
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
