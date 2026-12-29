#requires -Version 7.4
# Native, self-contained launcher. Zig supplies a Windows C toolchain and resource compiler.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Zig = $env:SAFEHOUSE_ZIG
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath "$PSScriptRoot\..").ProviderPath
$destination = [IO.Path]::GetFullPath($OutputDirectory,$PWD.Path)
$source = Join-Path $root 'src\SafehouseLauncher'
$path = Join-Path $destination 'SafehouseLauncher.exe'
if (Test-Path -LiteralPath $path) { throw "Refusing to overwrite $path" }
if (!$Zig) { $Zig = (Get-Command zig.exe -CommandType Application).Source }
$Zig = (Resolve-Path -LiteralPath $Zig).ProviderPath
$toolVersion = & $Zig version
if ($LASTEXITCODE -ne 0 -or $toolVersion -ne '0.14.1') { throw 'Use Zig 0.14.1 (SAFEHOUSE_ZIG or -Zig).' }
$metadata = [xml](Get-Content -LiteralPath "$root\Directory.Build.props" -Raw)
$v = [string]$metadata.Project.PropertyGroup[0].Version
$fileVersion = [string]$metadata.Project.PropertyGroup[0].FileVersion
if ($fileVersion -notmatch '^\d+\.\d+\.\d+\.\d+$' -or $v -notmatch '^[A-Za-z0-9.+-]+$') { throw 'Invalid version' }
$build = Join-Path ([IO.Path]::GetTempPath()) ('sh-launcher-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $build | Out-Null
Push-Location -LiteralPath $build
try {
    foreach($leaf in 'launcher.c','launcher_policy.h','launcher.rc','launcher.manifest'){
        Copy-Item -LiteralPath (Join-Path $source $leaf) -Destination $build
    }
    Copy-Item -LiteralPath "$root\src\L4D2Mods.Desktop\Assets\app.ico" -Destination $build
    @("#define BUILD_NUMBERS $($fileVersion.Replace('.',','))",('#define BUILD_TEXT "' + $fileVersion + '"'),('#define PRODUCT_TEXT "' + $v + '"')) |
        Set-Content -LiteralPath version.h -Encoding ascii
    & $Zig rc /fo launcher.res launcher.rc
    if ($LASTEXITCODE) { throw "Native resources failed: $LASTEXITCODE" }
    & $Zig cc -target x86_64-windows-gnu -Os -municode -Wall -Wextra -Werror '-Wl,--subsystem,windows' -o SafehouseLauncher.exe launcher.c launcher.res -luser32 -lversion -lshell32 -lole32 -lcomctl32 -ladvapi32
    if ($LASTEXITCODE) { throw "Native build failed: $LASTEXITCODE" }
    $exe = Get-Item -LiteralPath (Join-Path $build 'SafehouseLauncher.exe')
    if ($exe.VersionInfo.ProductName -cne 'L4D2ModManager' -or $exe.VersionInfo.FileDescription -cne 'Safehouse Launcher' -or $exe.VersionInfo.ProductVersion -cne $v) { throw 'Unexpected launcher metadata' }
    $file = $exe.OpenRead()
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($file)
        try {
            if ($pe.PEHeaders.CoffHeader.Machine -ne 'Amd64' -or $pe.PEHeaders.PEHeader.Subsystem -ne 'WindowsGui' -or $pe.HasMetadata) { throw 'Expected native x64 GUI executable' }
        } finally { $pe.Dispose() }
    } finally { $file.Dispose() }
    [void][IO.Directory]::CreateDirectory($destination)
    [IO.File]::Copy($exe.FullName,$path,$false)
    Get-FileHash -LiteralPath $path -Algorithm SHA256
} finally {
    Pop-Location
    # Only remove generated files in this unique scratch folder.
    if ((Resolve-Path -LiteralPath $build).ProviderPath -eq $build -and !((Get-Item -LiteralPath $build).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        foreach ($leaf in 'version.h','app.ico','launcher.manifest','launcher.rc','launcher.res','launcher.c','launcher_policy.h','SafehouseLauncher.exe','SafehouseLauncher.pdb') {
            $part = Join-Path $build $leaf
            if (Test-Path -LiteralPath $part -PathType Leaf) { Remove-Item -LiteralPath $part -Force }
        }
        if (!(Get-ChildItem -LiteralPath $build -Force)) { [IO.Directory]::Delete($build,$false) }
    }
}
