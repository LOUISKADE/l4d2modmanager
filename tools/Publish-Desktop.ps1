#requires -Version 7.4
# Build locally. This script never signs, tags, uploads or installs a release.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$Compatibility,
    [string]$OfflineSource,
    [string]$Zig = $env:SAFEHOUSE_ZIG,
    [ValidateNotNullOrEmpty()][string]$LauncherExe
)
$ErrorActionPreference = 'Stop'
$target = if ($Compatibility) { 'win-x64-compat' } else { 'win-x64' }
$root = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
$destination = Join-Path $root $target
if (Test-Path -LiteralPath $destination) { throw "Choose a new output folder. Already exists: $destination" }
if ($LauncherExe) {
    # Both desktop targets may reuse a single trusted local build. Check before restoring or publishing.
    $LauncherExe = [IO.Path]::GetFullPath($LauncherExe, $PWD.Path)
    $null = & "$PSScriptRoot/Get-LauncherVersion.ps1" -LauncherExe $LauncherExe
}
$work = Join-Path $root "build-$target-$([guid]::NewGuid().ToString('N'))"
$project = "src/L4D2Mods.Desktop/L4D2Mods.Desktop.csproj"
$launcherSource = $LauncherExe
if (!$launcherSource) {
    $nativeStage = Join-Path $work 'native'
    & "$PSScriptRoot/Build-Launcher.ps1" -OutputDirectory $nativeStage -Zig $Zig | Out-Null
    $launcherSource = Join-Path $nativeStage 'SafehouseLauncher.exe'
}
$null = & "$PSScriptRoot/Get-LauncherVersion.ps1" -LauncherExe $launcherSource
$launcherSourceHash = (Get-FileHash -LiteralPath $launcherSource -Algorithm SHA256).Hash
$options = @('--artifacts-path', $work, '--disable-build-servers',
    "-p:SafehouseCompatibility=$($Compatibility.IsPresent)", '-p:Configuration=Release',
    "-p:SafehouseEmbeddedLauncher=$launcherSource")
$feed = @()
if ($OfflineSource) {
    $feed = @('--source', (Resolve-Path -LiteralPath $OfflineSource).Path, '-p:NuGetAudit=false')
}
Push-Location -LiteralPath (Join-Path $PSScriptRoot '..')
try {
    dotnet restore $project --locked-mode @options @feed
    if ($LASTEXITCODE) { throw 'Locked restore failed.' }
    dotnet publish $project -c Release --no-restore -o $destination @options
    if ($LASTEXITCODE) { throw 'Desktop publish failed.' }
    $exe = Join-Path $destination 'L4D2Mods.Desktop.exe'
    $actual = & "$PSScriptRoot/Get-DesktopTarget.ps1" -DesktopExe $exe
    if ($actual -cne $target) { throw "Unexpected build target $actual" }
    # Exercise the actual single-file host, WPF resource dictionaries and native SQLite.
    # The wrong target must be rejected even if a previous build left a usable host behind.
    foreach ($id in 'win-x64', 'win-x64-compat') {
        $expected = if ($id -ceq $target) { 0 } else { 41 }
        $process = Start-Process -FilePath $exe -ArgumentList '--safehouse-check-startup', $id `
            -WorkingDirectory $destination -WindowStyle Hidden -PassThru
        try {
            if (!$process.WaitForExit(60000)) { throw "Startup check timed out for $id." }
            if ($process.ExitCode -ne $expected) {
                throw "Host $target returned $($process.ExitCode) for $id. Expected $expected."
            }
        } finally { $process.Dispose() }
    }
    & "$PSScriptRoot/../src/L4D2Mods.Uninstaller/build-uninstaller.ps1" -OutputExe "$destination/Uninstall.exe"
    $launcher = Join-Path $destination 'SafehouseLauncher.exe'
    # The desktop build can take minutes. Recheck under a short read lock and copy that exact stream.
    $source = [IO.File]::OpenRead($launcherSource)
    try {
        $null = & "$PSScriptRoot/Get-LauncherVersion.ps1" -LauncherExe $launcherSource
        $copyHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($source))
        if ($copyHash -cne $launcherSourceHash) { throw 'Launcher changed during desktop publish.' }
        $source.Position = 0
        $output = [IO.File]::Open($launcher, 'CreateNew', 'Write', 'None')
        try { $source.CopyTo($output) } finally { $output.Dispose() }
    } finally { $source.Dispose() }
    $null = & "$PSScriptRoot/Get-LauncherVersion.ps1" -LauncherExe $launcher
    Get-FileHash -LiteralPath $launcher -Algorithm SHA256
    $process = Start-Process -FilePath $launcher -ArgumentList '--check' -WorkingDirectory $destination -WindowStyle Hidden -PassThru
    try {
        if (!$process.WaitForExit(75000)) { throw 'Launcher self-check timed out.' }
        if ($process.ExitCode -ne 0) { throw "Launcher diagnostics failed for $target (code $($process.ExitCode))." }
    } finally { $process.Dispose() }
    Get-FileHash -LiteralPath $exe -Algorithm SHA256
} finally {
    Pop-Location
}
