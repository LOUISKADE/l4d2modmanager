#requires -Version 7.4
# Inspect the exact locked image that will be shipped. A filename is not a build identifier.
param([Parameter(Mandatory)][string]$DesktopExe)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $DesktopExe
$stream = $file.OpenRead()
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        if ($pe.PEHeaders.CoffHeader.Machine -ne 'Amd64' -or
            $file.VersionInfo.ProductName -cne 'L4D2ModManager') {
            throw 'Expected the Safehouse x64 desktop host.'
        }
        # IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS, bit 0 = IMAGE_DLLCHARACTERISTICS_EX_CET_COMPAT
        $entry = @($pe.ReadDebugDirectory() | Where-Object { [int]$_.Type -eq 20 })
        if ($entry.Count -ne 1 -or $entry[0].DataSize -lt 2) { throw 'Cannot verify host CET flags.' }
        $stream.Position = $entry[0].DataPointer
        $flags = $stream.ReadByte()
        if ($flags -lt 0) { throw 'Truncated host debug data.' }
        $cet = ($flags -band 1) -ne 0
        if ($cet -and $file.VersionInfo.FileDescription -ceq 'L4D2Mods.Desktop') { return 'win-x64' }
        if (!$cet -and $file.VersionInfo.FileDescription -ceq 'L4D2Mods.Desktop (Compatibility)') {
            return 'win-x64-compat'
        }
        throw 'The host CET flag and build label disagree. Rebuild in a fresh artifacts directory.'
    } finally { $pe.Dispose() }
} finally { $stream.Dispose() }
