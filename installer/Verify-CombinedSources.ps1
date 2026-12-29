#requires -Version 7.4
# Called by ISPP only for a combined build. Never launches any of the input files.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StandardExe,
    [Parameter(Mandatory)][string]$CompatibilityExe
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-PackageIdentity([string]$Path, [string]$Description) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band ([IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint)) {
        throw "Not an ordinary file: $Path"
    }
    $inputFile = $item.OpenRead()
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($inputFile)
        try {
            # The x64 .NET Framework uninstaller uses a CLR MethodDef token and
            # has no native entry RVA. The desktop host is native.
            $isUninstaller = $Description -ceq 'L4D2 安全屋 MOD 管理器 卸载程序'
            $entryValid = if ($isUninstaller) {
                $pe.HasMetadata -and
                    (($pe.PEHeaders.CorHeader.EntryPointTokenOrRelativeVirtualAddress -band 0xff000000) -eq 0x06000000) -and
                    (($pe.PEHeaders.CorHeader.EntryPointTokenOrRelativeVirtualAddress -band 0xffffff) -gt 0)
            } else {
                !$pe.HasMetadata -and $pe.PEHeaders.PEHeader.AddressOfEntryPoint -ne 0
            }
            if ($pe.PEHeaders.CoffHeader.Machine -ne 'Amd64' -or $pe.PEHeaders.IsDll -or !$entryValid) {
                throw "Expected an x64 executable: $Path"
            }
            $versionPath = if ($Path.Length -ge 248 -and -not $Path.StartsWith('\\?\', [StringComparison]::Ordinal)) { "\\?\$Path" } else { $Path }
            $v = [Diagnostics.FileVersionInfo]::GetVersionInfo($versionPath)
            if ($v.ProductName -cne 'L4D2ModManager' -or $v.FileDescription -cne $Description) {
                throw "Product identity mismatch: $Path"
            }
            return $v
        } finally { $pe.Dispose() }
    } finally { $inputFile.Dispose() }
}

$version = $null
$launcherHash = $null
foreach ($pair in @(
    @{ Path = $StandardExe; Target = 'win-x64'; Label = 'L4D2Mods.Desktop' },
    @{ Path = $CompatibilityExe; Target = 'win-x64-compat'; Label = 'L4D2Mods.Desktop (Compatibility)' }
)) {
    $exe = Get-Item -LiteralPath $pair.Path
    if ($exe.Name -cne 'L4D2Mods.Desktop.exe' -or $exe.Length -lt 10MB -or $exe.Length -gt 512MB) {
        throw "Expected a published single-file desktop host: $exe"
    }
    $target = & "$PSScriptRoot\..\tools\Get-DesktopTarget.ps1" -DesktopExe $exe.FullName
    if ($target -cne $pair.Target) { throw "CET target mismatch: $exe" }
    $hostVersion = Read-PackageIdentity $exe.FullName $pair.Label
    if ($hostVersion.ProductVersion -cnotmatch '^\d+\.\d+\.\d+(?:-rc\.[1-9]\d*)?(?:\+[A-Za-z0-9.-]+)?$') {
        throw "Invalid desktop version: $exe"
    }
    if (!$version) { $version = $hostVersion }
    if ($hostVersion.ProductVersion -cne $version.ProductVersion -or $hostVersion.FileVersion -cne $version.FileVersion) {
        throw 'Desktop versions or revisions differ.'
    }
    $folder = $exe.DirectoryName
    $remove = Read-PackageIdentity "$folder\Uninstall.exe" 'L4D2 安全屋 MOD 管理器 卸载程序'
    if ($remove.ProductVersion -cne $version.ProductVersion.Split('+')[0] -or $remove.FileVersion -cne $version.FileVersion) {
        throw "Uninstaller version mismatch: $folder"
    }
    $launcher = Join-Path $folder 'SafehouseLauncher.exe'
    $image = [IO.File]::OpenRead($launcher)
    try {
        $null = & "$PSScriptRoot\..\tools\Get-LauncherVersion.ps1" -LauncherExe $launcher
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($image))
    } finally { $image.Dispose() }
    if ($launcherHash -and $digest -cne $launcherHash) { throw 'Both targets must use the same launcher bytes.' }
    $launcherHash = $digest
}
