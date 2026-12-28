#requires -Version 7.4
# Build locally. This script never signs, tags, uploads or installs a release.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$Compatibility,
    [string]$OfflineSource
)
$ErrorActionPreference = 'Stop'
$target = if ($Compatibility) { 'win-x64-compat' } else { 'win-x64' }
$root = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
$destination = Join-Path $root $target
if (Test-Path -LiteralPath $destination) { throw "Choose a new output folder. Already exists: $destination" }
$work = Join-Path $root "build-$target-$([guid]::NewGuid().ToString('N'))"
$project = "src/L4D2Mods.Desktop/L4D2Mods.Desktop.csproj"
$options = @('--artifacts-path', $work, '--disable-build-servers',
    "-p:SafehouseCompatibility=$($Compatibility.IsPresent)", '-p:Configuration=Release')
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
    & "$PSScriptRoot/../src/L4D2Mods.Uninstaller/build-uninstaller.ps1" -OutputExe "$destination/Uninstall.exe"
    Get-FileHash -LiteralPath $exe -Algorithm SHA256
} finally {
    Pop-Location
}
