# 在同版源码已构建的副本中运行，所有写入仅针对本次生成的虚构游戏目录。
param([ValidateSet('Release', 'Debug')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$probe = Join-Path $PSScriptRoot "../tools/L4D2Mods.Probe/bin/$Configuration/net10.0-windows/L4D2Mods.Probe.dll"
if (!(Test-Path -LiteralPath $probe)) { throw '请先构建 Probe。' }

$root = [IO.Directory]::CreateTempSubdirectory('safehouse-plan-').FullName
$game = Join-Path $root 'left4dead2'
$config = Join-Path $game 'addonlist.txt'
$plan = Join-Path $root 'plan.json'
$baseline = Join-Path $root 'baseline.json'
$work = Join-Path $root 'work'
$common = @('--game-root', $root, '--work-dir', $work, '--plan', $plan)
$original = "`"AddonList`"`n{`n`"a.vpk`" `"1`"`n`"b.vpk`" `"1`"`n}`n"
$desired = '{"items":[{"key":"a.vpk","enabled":false},{"key":"b.vpk","enabled":false}]}'
$matching = $desired.Replace('false', 'true')

function Invoke-ProbeCase([int]$Expected, [string[]]$Arguments, [string]$ExpectedText = $original) {
    $output = & dotnet $probe @Arguments 2>&1
    if ($LASTEXITCODE -ne $Expected -or [IO.File]::ReadAllText($config) -cne $ExpectedText) {
        throw "Probe 退出码或清单内容异常，命令 $Arguments，输出 $output"
    }
    [Console]::WriteLine("PASS $($Arguments -join ' ')")
    return $output -join "`n"
}

try {
    [void][IO.Directory]::CreateDirectory((Join-Path $game 'addons'))
    [IO.File]::WriteAllText($config, $original)
    [IO.File]::WriteAllText($plan, $desired)
    $preview = @('apply') + $common
    $write = $preview + @('--commit', '--no-game-check')
    $null = Invoke-ProbeCase 0 $preview
    $null = Invoke-ProbeCase 2 ($preview + @('--commit', 'false', '--no-game-check', 'false'))
    $null = Invoke-ProbeCase 2 ($preview + @('--commit', '--no-game-check=false'))
    $null = Invoke-ProbeCase 2 ($preview + @('--commit=false', '--no-game-check'))
    $null = Invoke-ProbeCase 2 ($preview + @('--commit', '--no-game-check', 'false'))
    $null = Invoke-ProbeCase 2 ($write + @('--commit', 'false'))
    $null = Invoke-ProbeCase 2 ($write + @('--baseline'))
    $null = Invoke-ProbeCase 2 ($write + @('--baseline', $baseline))
    foreach ($invalid in @('{', 'null', '{"items":[]}', '{"items":[null]}', '{"items":[{"key":"a.vpk"}]}',
            '{"items":[{"key":"a.vpk","enabled":true},{"key":"A.vpk","enabled":false}]}')) {
        [IO.File]::WriteAllText($baseline, $invalid)
        $null = Invoke-ProbeCase 2 ($write + @('--baseline', $baseline))
        $null = Invoke-ProbeCase 2 (@('plan') + $common + @('--baseline', $baseline))
    }

    # a 冲突时连无冲突的 b 也不写。修复基线后，同一提交命令才能改动两项。
    $compare = @('plan') + $common + @('--baseline', $baseline, '--json')
    [IO.File]::WriteAllText($baseline, '{"items":[{"key":"a.vpk","enabled":false},{"key":"b.vpk","enabled":true}]}')
    $check = (Invoke-ProbeCase 0 $compare) | ConvertFrom-Json
    if ($check.conflictCount -ne 1 -or $check.changeCount -ne 1 -or $check.willWrite) { throw '冲突预览与提交不一致。' }
    $dryRun = (Invoke-ProbeCase 0 ($preview + @('--baseline', $baseline, '--json'))) | ConvertFrom-Json
    if ($dryRun.conflictCount -ne 1 -or $dryRun.willWrite) { throw 'apply 预览忽略了冲突。' }
    $null = Invoke-ProbeCase 2 ($write + @('--baseline', $baseline))
    [IO.File]::WriteAllText($baseline, $matching)
    $check = (Invoke-ProbeCase 0 $compare) | ConvertFrom-Json
    if ($check.conflictCount -ne 0 -or $check.changeCount -ne 2 -or !$check.willWrite) { throw '有效基线未生效。' }
    $null = Invoke-ProbeCase 0 ($write + @('--baseline', $baseline)) $original.Replace('"1"', '"0"')
}
finally {
    $target = (Resolve-Path -LiteralPath $root).ProviderPath
    $parent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())
    if ((Split-Path -Parent $target) -eq $parent -and (Split-Path -Leaf $target) -like 'safehouse-plan-*') {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
