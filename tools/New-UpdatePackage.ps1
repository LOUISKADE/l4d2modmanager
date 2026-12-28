# Creates an offline release asset. It never uploads, changes tags or publishes a release.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DesktopExe,
    [Parameter(Mandatory)][string]$SigningKeyPath,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$binary = Get-Item -LiteralPath $DesktopExe
$version = ($binary.VersionInfo.ProductVersion -split '\+')[0]
if ($binary.Name -cne 'L4D2Mods.Desktop.exe' -or $version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -or
    $binary.VersionInfo.ProductName -ne 'L4D2ModManager' -or $binary.Length -lt 10MB -or $binary.Length -gt 512MB) {
    throw 'Expected a stable published L4D2Mods.Desktop.exe (win-x64 single file).'
}
$publicKey = Join-Path $PSScriptRoot '..\src\L4D2Mods.Infrastructure\Updates\ReleaseKey.pem'
$key = [Security.Cryptography.ECDsa]::Create()
$trusted = [Security.Cryptography.ECDsa]::Create()
$privateBytes = $null
$temp = $null
$created = $false
try {
    $trusted.ImportFromPem([IO.File]::ReadAllText($publicKey))
    $privateBytes = [Security.Cryptography.ProtectedData]::Unprotect(
        [IO.File]::ReadAllBytes((Get-Item -LiteralPath $SigningKeyPath).FullName),
        [Text.Encoding]::UTF8.GetBytes('LOUISKADE/L4D2ModManager/release/1'),
        [Security.Cryptography.DataProtectionScope]::CurrentUser)
    $used = 0
    $key.ImportPkcs8PrivateKey($privateBytes,[ref]$used)
    if ($used -ne $privateBytes.Length -or
        [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) -cne [Convert]::ToBase64String($trusted.ExportSubjectPublicKeyInfo())) {
        throw 'This signing identity does not match the pinned verification key.'
    }
    $output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
    $temp = Join-Path $output ("update-"+[guid]::NewGuid().ToString('N')+".tmp")
    $source = [IO.File]::Open($binary.FullName,'Open','Read','Read')
    try {
        $target = & "$PSScriptRoot/Get-DesktopTarget.ps1" -DesktopExe $binary.FullName
        $asset = Join-Path $output "L4D2ModManager-Update-v$version-$target.zip"
        $length = $source.Length.ToString([Globalization.CultureInfo]::InvariantCulture)
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($source))
        $source.Position = 0
        $data = [Text.Encoding]::ASCII.GetBytes("LOUISKADE/l4d2modmanager\n$target\nv$version\n$length\n$hash\n".Replace('\n',[string][char]10))
        $proof = $key.SignData($data,[Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
        $zip = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
        $created = $true
        try {
            $entry = $zip.CreateEntry($binary.Name, [IO.Compression.CompressionLevel]::Optimal).Open()
            try { $source.CopyTo($entry) } finally { $entry.Dispose() }
            $sig = $zip.CreateEntry('update.sig').Open()
            try { $sig.Write($proof,0,$proof.Length) } finally { $sig.Dispose() }
        } finally { $zip.Dispose() }
    } finally { $source.Dispose() }
    if ((Get-Item -LiteralPath $temp).Length -gt 512MB) { throw 'Update asset exceeds 512 MiB.' }
    [IO.File]::Move($temp,$asset)
    $created = $false
    Get-FileHash -LiteralPath $asset -Algorithm SHA256
} finally {
    if ($null -ne $privateBytes) { [Array]::Clear($privateBytes,0,$privateBytes.Length) }
    $key.Dispose()
    $trusted.Dispose()
    if ($created) { [IO.File]::Delete($temp) }
}
