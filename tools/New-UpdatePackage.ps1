#requires -Version 7.4
# Create offline release assets only. ProofPath is a local receipt, never a ZIP entry.
[CmdletBinding(DefaultParameterSetName='Desktop')]
param(
    [Parameter(Mandatory,Position=0,ParameterSetName='Desktop')][string]$DesktopExe,
    [Parameter(Mandatory,ParameterSetName='Launcher')][string]$LauncherExe,
    [Parameter(Mandatory,Position=1)][string]$SigningKeyPath,
    [Parameter(Mandatory,Position=2)][string]$OutputDirectory,
    [Parameter()][ValidateNotNullOrEmpty()][string]$ProofPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function New-ReleaseSignature([byte[]]$Data) {
    $publicKey = Join-Path $PSScriptRoot '..\src\L4D2Mods.Infrastructure\Updates\ReleaseKey.pem'
    $key = [Security.Cryptography.ECDsa]::Create()
    $trusted = [Security.Cryptography.ECDsa]::Create()
    $privateBytes = $null
    try {
        $trusted.ImportFromPem([IO.File]::ReadAllText($publicKey))
        $privateBytes = [Security.Cryptography.ProtectedData]::Unprotect(
            [IO.File]::ReadAllBytes((Get-Item -LiteralPath $SigningKeyPath).FullName),
            [Text.Encoding]::UTF8.GetBytes('LOUISKADE/L4D2ModManager/release/1'),
            [Security.Cryptography.DataProtectionScope]::CurrentUser)
        $used = 0
        $key.ImportPkcs8PrivateKey($privateBytes,[ref]$used)
        if ($used -ne $privateBytes.Length -or $key.ExportParameters($false).Curve.Oid.Value -cne '1.2.840.10045.3.1.7' -or
            [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) -cne [Convert]::ToBase64String($trusted.ExportSubjectPublicKeyInfo())) {
            throw 'This signing identity does not match the pinned P-256 verification key.'
        }
        $proof = $key.SignData($Data,[Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
        if ($proof.Length -ne 64) { throw 'Unexpected release signature length.' }
        return ,$proof
    } finally {
        if ($null -ne $privateBytes) { [Array]::Clear($privateBytes,0,$privateBytes.Length) }
        $key.Dispose()
        $trusted.Dispose()
    }
}

$launcher = $PSCmdlet.ParameterSetName -eq 'Launcher'
if ($launcher) {
    $binary = Get-Item -LiteralPath $LauncherExe
    $limit = 8MB
    $repo = 'LOUISKADE/l4d2modmanager-launcher'
} else {
    $binary = Get-Item -LiteralPath $DesktopExe
    $limit = 512MB
    $repo = 'LOUISKADE/l4d2modmanager'
}
if ($binary.PSIsContainer -or ($binary.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Expected a regular file.' }

$archiveCreated = $proofCreated = $false
$source = $binary.OpenRead() # Exclude writers and renames before inspecting version resources.
try {
    if ($source.Length -le 0 -or $source.Length -gt $limit) { throw 'Invalid payload size.' }
    if ($launcher) {
        $version = & "$PSScriptRoot/Get-LauncherVersion.ps1" -LauncherExe $binary.FullName
        $target = 'launcher-win-x64'
        $name = "SafehouseLauncher-Update-v$version-win-x64.zip"
    } else {
        if ($binary.Name -cne 'L4D2Mods.Desktop.exe' -or $source.Length -lt 10MB) {
            throw 'Expected a published L4D2Mods.Desktop.exe (win-x64 single file).'
        }
        $fullPath = $binary.FullName
        $versionPath = if ($fullPath.Length -ge 248 -and -not $fullPath.StartsWith('\\', [StringComparison]::Ordinal) -and [IO.Path]::GetPathRoot($fullPath).Length -eq 3) { "\\?\$fullPath" } else { $fullPath }
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($versionPath).ProductVersion.Split('+')[0]
        $target = & "$PSScriptRoot/Get-DesktopTarget.ps1" -DesktopExe $binary.FullName
        $name = "L4D2ModManager-Update-v$version-$target.zip"
    }
    $parsed = $null
    if (![Version]::TryParse($version,[ref]$parsed) -or $parsed.Build -lt 0 -or $parsed.ToString(3) -cne $version) {
        throw 'Expected a canonical stable release version.'
    }
    $output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory,$PWD.Path)).FullName
    $asset = Join-Path $output $name
    if ([IO.Path]::Exists($asset)) { throw "Refusing to overwrite $asset" }
    if ($ProofPath) {
        $path = [IO.Path]::GetFullPath($ProofPath,$PWD.Path)
        if ($path -eq $asset -or [IO.Path]::Exists($path)) { throw "Occupied proof path: $path" }
        $proofTemp = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
    }
    $temp = Join-Path $output ([IO.Path]::GetRandomFileName())
    $zip = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
    $archiveCreated = $true
    try {
        $entry = $zip.CreateEntry($binary.Name, [IO.Compression.CompressionLevel]::Optimal).Open()
        $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
        try {
            $buffer = [byte[]]::new(128KB)
            while (($n = $source.Read($buffer,0,$buffer.Length)) -gt 0) {
                $hash.AppendData($buffer,0,$n)
                $entry.Write($buffer,0,$n)
            }
            $digest = [Convert]::ToHexString($hash.GetHashAndReset())
        } finally { $hash.Dispose(); $entry.Dispose() }
        if ($source.Position -ne $source.Length) { throw 'Truncated payload.' }
        $length = $source.Position.ToString([Globalization.CultureInfo]::InvariantCulture)
        $data = [Text.Encoding]::ASCII.GetBytes(($repo,$target,"v$version",$length,$digest,'' -join [char]10))
        $proof = New-ReleaseSignature $data
        $sig = $zip.CreateEntry('update.sig').Open()
        try { $sig.Write($proof,0,$proof.Length) } finally { $sig.Dispose() }
    } finally { $zip.Dispose() }
    if ((Get-Item -LiteralPath $temp).Length -gt $limit) { throw "Update ZIP exceeds $limit bytes." }
    if ($ProofPath) {
        $receipt = [IO.File]::Open($proofTemp,'CreateNew','Write','None')
        $proofCreated = $true
        try {
            $receipt.Write($data,0,$data.Length)
            $receipt.Write($proof,0,$proof.Length)
            $receipt.Flush($true)
        } finally { $receipt.Dispose() }
        [IO.File]::Move($proofTemp,$path,$false)
        $proofCreated = $false
    }
    try { [IO.File]::Move($temp,$asset,$false) }
    catch {
        if ($ProofPath) { Write-Warning "ZIP publication failed. A separate proof remains at $path" }
        throw
    }
    $archiveCreated = $false
    Get-FileHash -LiteralPath $asset -Algorithm SHA256
} finally {
    $source.Dispose()
    if ($archiveCreated) { [IO.File]::Delete($temp) }
    if ($proofCreated) { [IO.File]::Delete($proofTemp) }
}
