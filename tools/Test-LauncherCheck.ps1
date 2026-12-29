#requires -Version 7.2
# Windows x64. Run only a trusted build of the native launcher, never a real Desktop host.
# A fresh child of WorkRoot contains all fixtures, compiler scratch files, and results.json.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Launcher,
    [Parameter(Mandatory)][string]$WorkRoot,
    [ValidateRange(5,120)][int]$TimeoutSeconds = 20,
    [string]$Zig = $env:SAFEHOUSE_ZIG
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows -or -not [Environment]::Is64BitOperatingSystem) { throw 'Windows x64 is required.' }
$source = Get-Item -LiteralPath $Launcher -Force
if ($source.PSIsContainer -or $source.Name -ine 'SafehouseLauncher.exe' -or
    ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Expected a local SafehouseLauncher.exe.' }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not [IO.File]::Exists($compiler)) { throw 'The Windows .NET Framework x64 C# compiler was not found.' }
$root = [IO.Path]::GetFullPath($WorkRoot)
if ($root -notmatch '^[A-Za-z]:\\.+' -or $root -eq $source.DirectoryName) { throw 'Choose a separate local scratch folder.' }
for ($parent = [IO.DirectoryInfo]::new($root); $parent; $parent = $parent.Parent) {
    if ($parent.Exists -and ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Linked output paths are unsupported.' }
}
$run = Join-Path $root ('launcher-qa-' + [guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $run) { throw 'The temporary path must be new.' }
[void][IO.Directory]::CreateDirectory($run)
$temp = [IO.Directory]::CreateDirectory((Join-Path $run 'temp')).FullName
$launcherHash = (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash

function Invoke-HiddenChild {
    param([string]$File, [string[]]$Options, [string]$Directory, [string]$Extraction = $temp, [string]$ChildTemp = $temp)
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $File
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($option in $Options) { $start.ArgumentList.Add($option) }
    # Per-child scratch locations only. Never change the caller's environment or system settings.
    $start.Environment['TEMP'] = $ChildTemp
    $start.Environment['TMP'] = $ChildTemp
    if ([string]::IsNullOrEmpty($Extraction)) {
        [void]$start.Environment.Remove('DOTNET_BUNDLE_EXTRACT_BASE_DIR')
    } else {
        $start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $Extraction
    }
    $process = [Diagnostics.Process]::new()
    try {
        $process.StartInfo = $start
        if (-not $process.Start()) { throw "Could not start $File" }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(1000 * $TimeoutSeconds)) {
            # Only this test process tree, never a process found by name or window.
            if (-not $process.HasExited) { $process.Kill($true) }
            [void]$process.WaitForExit(3000)
            throw "Timed out testing $Directory"
        }
        if ($File -eq $compiler -and $process.ExitCode -ne 0) {
            throw ($stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult())
        }
        return $process.ExitCode
    } finally { $process.Dispose() }
}

# Stub hosts can only check the exact two diagnostic arguments and return a status.
# No Steam, WPF, network, registry, or user data access. A mismatch is distinguishable
# from an explicit target rejection by the fixture.
function New-TestHost {
    param([string]$Name, [string]$Description, [string]$Target, [string]$Product = 'L4D2ModManager',
          [string]$Version = '3.6.0-rc.1', [string]$Arch = 'x64')
    $cs = Join-Path $run "$Name.cs"
    $exe = Join-Path $run "$Name.exe"
    $code = @"
using System;
using System.IO;
using System.Reflection;
[assembly:AssemblyTitle("$Description")]
[assembly:AssemblyProduct("$Product")]
[assembly:AssemblyInformationalVersion("$Version")]
[assembly:AssemblyFileVersion("3.6.0.0")]
class CheckHost {
    static int Main(string[] args) {
        if (args.Length != 2 || args[0] != "--safehouse-check-startup" || args[1] != "$Target") return 97;
        if (Environment.GetEnvironmentVariable("SAFEHOUSE_READY_TOKEN") != null) return 98;
        switch (new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory).Name) {
            case "target-mismatch": return 41;
            case "sqlite-failure": return 42;
            case "storage-failure": return 28;
            case "runtime-exit": return unchecked((int)0x80131506);
            case "other-exit": return 73;
            default: return 0;
        }
    }
}
"@
    [IO.File]::WriteAllText($cs, $code)
    $null = Invoke-HiddenChild -File $compiler -Directory $run -Options @(
        '/noconfig','/nologo','/target:winexe',"/platform:$Arch",'/optimize+',"/out:$exe",$cs
    )
    return $exe
}

$standard = New-TestHost 'standard' 'L4D2Mods.Desktop' 'win-x64'
$compat = New-TestHost 'compat' 'L4D2Mods.Desktop (Compatibility)' 'win-x64-compat'
$foreign = New-TestHost 'foreign' 'Unrelated Fixture' 'win-x64' -Product 'Unrelated'
$old = New-TestHost 'old' 'L4D2Mods.Desktop' 'win-x64' -Version '3.5.2'
$x86 = New-TestHost 'x86' 'L4D2Mods.Desktop' 'win-x64' -Arch 'x86'

function Test-CheckCase {
    param([string]$Name, [int]$Expected, [string]$Stub = $standard)
    $dir = [IO.Directory]::CreateDirectory((Join-Path $run $Name)).FullName
    $exe = Join-Path $dir 'SafehouseLauncher.exe'
    $desktop = Join-Path $dir 'L4D2Mods.Desktop.exe'
    [IO.File]::Copy($source.FullName, $exe, $false)
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne $launcherHash) { throw 'Launcher changed during test.' }
    if ($Name -eq 'malformed') { [IO.File]::WriteAllText($desktop, 'not a PE') }
    elseif ($Name -ne 'missing') { [IO.File]::Copy($Stub, $desktop, $false) }
    $options = @('--check')
    if ($Name -eq 'unexpected-argument') { $options += '--unexpected' }
    $extract = if ($Name -eq 'bad-extraction') { Join-Path $dir 'missing-base' }
        elseif ($Name -eq 'dot-net-blocked') { '' }
        elseif ($Name -eq 'bundle-subdir-blocked') { Join-Path $dir 'bundle-base' }
        else { $temp }
    $childTemp = if ($Name -eq 'dot-net-blocked') { Join-Path $dir 'temp-root' } else { $temp }
    if ($Name -eq 'dot-net-blocked') {
        [void][IO.Directory]::CreateDirectory($childTemp)
        [IO.File]::WriteAllText((Join-Path $childTemp '.net'), 'blocker')
    } elseif ($Name -eq 'bundle-subdir-blocked') {
        [void][IO.Directory]::CreateDirectory($extract)
        [IO.File]::WriteAllText((Join-Path $extract 'L4D2Mods.Desktop'), 'blocker')
    }
    $lock = $null
    try {
        if ($Name -eq 'locked') {
            $lock = [IO.File]::Open($desktop, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
        }
        $rc = Invoke-HiddenChild -File $exe -Directory $dir -Options $options -Extraction $extract -ChildTemp $childTemp
    } finally { if ($lock) { $lock.Dispose() } }
    [pscustomobject]@{ Name=$Name; Expected=$Expected; Actual=$rc; Passed=($rc -eq $Expected) }
}

$cases = @(
    Test-CheckCase 'missing' 50
    Test-CheckCase 'foreign' 51 $foreign
    Test-CheckCase 'malformed' 51
    Test-CheckCase 'old-version' 51 $old
    Test-CheckCase 'wrong-architecture' 51 $x86
    Test-CheckCase 'locked' 53
    Test-CheckCase 'unexpected-argument' 40
    Test-CheckCase '普通版 standard' 0
    Test-CheckCase 'compatibility' 0 $compat
    Test-CheckCase 'target-mismatch' 41
    Test-CheckCase 'sqlite-failure' 42
    Test-CheckCase 'storage-failure' 28
    Test-CheckCase 'runtime-exit' 54
    Test-CheckCase 'other-exit' 54
    Test-CheckCase 'bad-extraction' 58
    Test-CheckCase 'dot-net-blocked' 52
    Test-CheckCase 'bundle-subdir-blocked' 58
)

# Optionally compile and run the pure C policy tests directly against launcher_policy.h.
if ($Zig -and (Test-Path -LiteralPath $Zig)) {
    $policyTestSrc = Join-Path $PSScriptRoot '..\tests\SafehouseLauncher.Tests\policy_tests.c'
    if (Test-Path -LiteralPath $policyTestSrc) {
        $policyTestExe = Join-Path $run 'policy_tests.exe'
        & $Zig cc -target x86_64-windows-gnu -Wall -Wextra -Werror -o $policyTestExe $policyTestSrc
        if ($LASTEXITCODE -ne 0) { throw "Failed to compile launcher policy tests: $LASTEXITCODE" }
        $policyRc = Invoke-HiddenChild -File $policyTestExe -Directory $run -Options @()
        $cases += [pscustomobject]@{ Name='c-policy-unit-tests'; Expected=0; Actual=$policyRc; Passed=($policyRc -eq 0) }
    }
}
$failed = @($cases | Where-Object { -not $_.Passed })
$summary = [ordered]@{ LauncherSha256=$launcherHash; Mode='--check'; SyntheticDesktop=$true;
    Total=$cases.Count; Failed=$failed.Count; Results=$cases }
$summary | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $run 'results.json') -Encoding utf8
$cases
Write-Host "Results in $run"
if ($failed.Count) { throw "$($failed.Count) isolated launcher cases failed." }
