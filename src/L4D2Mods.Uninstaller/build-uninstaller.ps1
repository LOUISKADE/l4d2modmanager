param(
    [Parameter(Mandatory = $true)]
    [string]$OutputExe,
    [string]$Version = '1.0.3',
    [string]$FileVersion = '1.0.3.0',
    [string]$InformationalVersion = '1.0.3'
)

$ErrorActionPreference = 'Stop'
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir '..\..')
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$iconPath = Join-Path $repoRoot 'src\L4D2Mods.Desktop\Assets\app.ico'
$srcPath = Join-Path $scriptDir 'Program.cs'
$outDir = Split-Path -Parent $OutputExe
if (-not [string]::IsNullOrEmpty($outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}

$asmInfoPath = Join-Path $env:TEMP ("l4d2-uninst-asminfo-" + [Guid]::NewGuid().ToString('N') + ".cs")
@"
using System.Reflection;
[assembly: AssemblyTitle("L4D2 安全屋 MOD 管理器 卸载程序")]
[assembly: AssemblyProduct("L4D2ModManager")]
[assembly: AssemblyCompany("L4D2ModManager · B站：Louizs")]
[assembly: AssemblyCopyright("Free & Open Source · B站：Louizs")]
[assembly: AssemblyVersion("$FileVersion")]
[assembly: AssemblyFileVersion("$FileVersion")]
[assembly: AssemblyInformationalVersion("$InformationalVersion")]
"@ | Set-Content -Path $asmInfoPath -Encoding UTF8

try {
    & $csc /nologo /target:winexe /platform:x64 /optimize+ `
        "/win32icon:$iconPath" `
        "/out:$OutputExe" `
        /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
        $srcPath $asmInfoPath
    if ($LASTEXITCODE -ne 0) {
        throw "csc.exe failed with exit code $LASTEXITCODE"
    }
} finally {
    Remove-Item -Force $asmInfoPath -ErrorAction SilentlyContinue
}
