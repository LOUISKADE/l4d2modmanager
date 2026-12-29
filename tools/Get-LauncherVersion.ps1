#requires -Version 7.4
# Read the build version, or verify an explicit local image against it. Never run the image.
[CmdletBinding()]
param([ValidateNotNullOrEmpty()][string]$LauncherExe)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$lines = [IO.File]::ReadAllLines("$PSScriptRoot\..\src\SafehouseLauncher\version.txt")
if ($lines.Length -ne 1 -or $lines[0] -cnotmatch '\A(0|[1-9][0-9]{0,4})(?:\.(0|[1-9][0-9]{0,4})){2}(?:-rc\.[1-9][0-9]*)?\z') {
    throw 'Expected one canonical launcher version, e.g. 1.0.0 or 1.0.0-rc.1.'
}
$version = $lines[0]
$core = $version.Split('-')[0]
foreach ($part in $core.Split('.')) {
    if ([int]$part -gt 65535) { throw 'Launcher version exceeds a 16-bit PE version field.' }
}
if (!$PSBoundParameters.ContainsKey('LauncherExe')) { return $version }

$path = [IO.Path]::GetFullPath($LauncherExe, $PWD.Path)
if ($path -cnotmatch '\A[A-Za-z]:\\[^:]+\\SafehouseLauncher\.exe\z' -or [IO.DriveInfo]::new($path).DriveType -eq 'Network') {
    throw 'Expected a local SafehouseLauncher.exe.'
}
$file = Get-Item -LiteralPath $path -Force
if ($file.PSIsContainer -or $file.Name -cne 'SafehouseLauncher.exe' -or $file.Length -le 0 -or $file.Length -gt 8MB) {
    throw 'Expected a nonempty launcher no larger than 8 MiB.'
}
for ($item = $file.Directory; $item; $item = $item.Parent) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked launcher folder: $item" }
}
if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked launcher file.' }
$stream = $file.OpenRead()
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $h = $pe.PEHeaders
        if ($h.CoffHeader.Machine -ne 'Amd64' -or $h.IsDll -or $pe.HasMetadata -or $h.CorHeader -or
            $h.PEHeader.Magic -ne 'PE32Plus' -or $h.PEHeader.Subsystem -ne 'WindowsGui' -or !$h.PEHeader.AddressOfEntryPoint) {
            throw 'Expected a native x64 GUI launcher.'
        }
        $versionPath = if ($path.Length -ge 248 -and -not $path.StartsWith('\\?\', [StringComparison]::Ordinal)) { "\\?\$path" } else { $path }
        $v = [Diagnostics.FileVersionInfo]::GetVersionInfo($versionPath)
        if ($v.ProductName -cne 'L4D2ModManager' -or $v.FileDescription -cne 'Safehouse Launcher' -or
            $v.OriginalFilename -cne 'SafehouseLauncher.exe' -or $v.InternalName -cne 'SafehouseLauncher' -or
            $v.Comments -cne 'Safehouse.Launcher.Protocol/1' -or $v.ProductVersion -cne $version -or
            $v.FileVersion -cne "$core.0" -or $v.FileVersionRaw.ToString() -cne "$core.0" -or
            $v.ProductVersionRaw.ToString() -cne "$core.0") {
            throw "Launcher identity, interface or version mismatch. Expected $version."
        }
    } finally { $pe.Dispose() }
} finally { $stream.Dispose() }
return $version
