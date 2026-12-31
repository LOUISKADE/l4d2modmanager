#requires -Version 7.4
# Use trusted local publish outputs only. The smoke installer never registers or creates links.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StandardDir,
    [Parameter(Mandatory)][string]$CompatibilityDir,
    [Parameter(Mandatory)][string]$WorkRoot,
    [string]$Compiler = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitOperatingSystem) { throw 'Windows x64 required.' }
$standard = (Get-Item -LiteralPath $StandardDir).FullName
$compat = (Get-Item -LiteralPath $CompatibilityDir).FullName
$root = [IO.Path]::GetFullPath($WorkRoot, $PWD.Path)
if ($root -notmatch '^[A-Za-z]:\\.+' -or $root -in $standard,$compat) { throw 'Use a separate local scratch directory.' }
for ($dir = [IO.DirectoryInfo]::new($root); $dir; $dir = $dir.Parent) {
    if ($dir.Exists -and $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Choose a plain scratch directory.' }
}
$run = Join-Path $root ('inno-' + [guid]::NewGuid().ToString('N').Substring(0,12))
if ([IO.Path]::Exists($run)) { throw 'Output directory already exists.' }
$temp = [IO.Directory]::CreateDirectory("$run\temp").FullName
$dest = Join-Path $run '安装及升级测试'
$script = Join-Path $PSScriptRoot '..\installer\L4D2ModManager.iss'
Write-Host "Logs and fixtures in $run"
& $Compiler "/O$run" /DIsolatedSmoke=1 "/DSourceDir=$standard" "/DCompatSourceDir=$compat" $script *> "$run\compile.log"
if ($LASTEXITCODE) { Get-Content "$run\compile.log" -Tail 10; throw 'Cannot compile smoke installer.' }
$setup = @(Get-ChildItem -LiteralPath $run -File -Filter '*-combined-smoke.exe')
if ($setup.Count -ne 1) { throw 'Expected exactly one combined smoke installer.' }

function Invoke-Smoke([string]$Name, [string]$Exe, [string[]]$Options, [int[]]$Expected) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Exe
    $start.WorkingDirectory = $run
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = 'Hidden'
    foreach ($arg in @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/LOG=$run\$Name.log") + $Options) {
        $start.ArgumentList.Add($arg)
    }
    $start.Environment['TEMP'] = $start.Environment['TMP'] = $temp
    $child = [Diagnostics.Process]::Start($start)
    try {
        if (!$child.WaitForExit(90000)) { throw "Timed out: $Name" }
        Write-Host "$Name exit=$($child.ExitCode)"
        if ($child.ExitCode -notin $Expected) { throw "Unexpected exit in $Name. See $run\$Name.log" }
    } finally { $child.Dispose() }
}

$programs = 'L4D2Mods.Desktop.exe','Uninstall.exe','SafehouseLauncher.exe'
function Assert-Installed([string]$Source) {
    foreach ($file in $programs) {
        if ((Get-FileHash -LiteralPath "$dest\$file").Hash -ne (Get-FileHash -LiteralPath "$Source\$file").Hash) {
            throw "$file changed unexpectedly. Expected files from $Source."
        }
    }
}
$base = @('/SP-', '/NOICONS', '/NOCLOSEAPPLICATIONS', "/DIR=$dest", '/ConfirmHostChange=1')
$install = $setup[0].FullName
$uninstall = "$dest\unins000.exe"
Invoke-Smoke 'initial' $install $base @(0)
Assert-Installed $standard
foreach ($file in $programs) {
    # A late failure must not leave the first component already switched.
    $lock = [IO.File]::Open("$dest\$file", 'Open', 'Read', 'Read')
    try { Invoke-Smoke "busy-$file" $install ($base + '/Host=compat') @(3) }
    finally { $lock.Dispose() }
    if (!(Select-String -LiteralPath "$run\busy-$file.log" -SimpleMatch 'Installation canceled before replacing' -Quiet)) { throw 'Missing preflight guard.' }
    Assert-Installed $standard
}
$lockedFile = "$dest\Uninstall.exe"
$before = [IO.File]::GetAttributes($lockedFile)
try {
    [IO.File]::SetAttributes($lockedFile, $before -bor [IO.FileAttributes]::ReadOnly)
    Invoke-Smoke 'readonly' $install ($base + '/Host=compat') @(3)
} finally { [IO.File]::SetAttributes($lockedFile, $before) }
Assert-Installed $standard
Invoke-Smoke 'switch' $install ($base + '/Host=compat') @(0)
Assert-Installed $compat
Invoke-Smoke 'switch-back' $install $base @(0)
Assert-Installed $standard

# Simulate an independent update to the desktop. Then replace each uninstallation
# target with an unrelated file and check that removing the obstacle enables retry.
$desktop = "$dest\L4D2Mods.Desktop.exe"
[IO.File]::Copy("$compat\L4D2Mods.Desktop.exe", $desktop, $true)
foreach ($file in $programs[0..1]) {
    $path = "$dest\$file"
    [IO.File]::Move($path, "$path.owned")
    [IO.File]::WriteAllText($path, 'private file')
    Invoke-Smoke "foreign-$file" $uninstall @() @(1)
    if (![IO.File]::Exists($path) -or [IO.File]::ReadAllText($path) -cne 'private file') { throw "Removed foreign $file." }
    [IO.File]::Move($path, "$path.kept")
    [IO.File]::Move("$path.owned", $path)
}
$userFile = Join-Path ([IO.Directory]::CreateDirectory("$dest\userfiles").FullName) 'SafehouseLauncher.exe'
[IO.File]::WriteAllText($userFile, 'nested unrelated file')
Invoke-Smoke 'uninstall-retry' $uninstall @() @(0)
# Inno can finish its final cleanup after the original uninstaller process exits.
$wait = [Diagnostics.Stopwatch]::StartNew()
foreach ($file in $programs + 'unins000.exe') {
    $path = "$dest\$file"
    while ([IO.File]::Exists($path) -and $wait.Elapsed.TotalSeconds -lt 10) { Start-Sleep -Milliseconds 100 }
    if ([IO.File]::Exists($path)) { throw "Unexpected retained $file." }
}
if ([IO.File]::ReadAllText($userFile) -cne 'nested unrelated file') { throw 'Lost nested user file.' }
foreach ($file in $programs[0..1]) {
    if ([IO.File]::ReadAllText("$dest\$file.kept") -cne 'private file') { throw "Lost unrelated $file." }
}
Write-Host 'PASS occupied switch, retry, independent desktop update, foreign files and uninstall retry'
