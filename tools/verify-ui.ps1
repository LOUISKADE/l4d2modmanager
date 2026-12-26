[CmdletBinding()]
param(
    [ValidateSet('Draft', 'Strict')]
    [string]$Stage = 'Draft',

    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
)

$ErrorActionPreference = 'Stop'

$desktopRoot = Join-Path $RepoRoot 'src\L4D2Mods.Desktop'
if (-not (Test-Path $desktopRoot)) {
    throw "Desktop project directory not found: $desktopRoot"
}

$violations = New-Object System.Collections.Generic.List[string]

function Add-Violation {
    param([string]$Rule, [string]$Path, [string]$Detail)
    $rel = [System.IO.Path]::GetRelativePath($RepoRoot, $Path)
    $violations.Add("[$Rule] ${rel}: $Detail")
}

function Get-XamlKeysAndTypes {
    param([string]$FilePath)
    $map = @{}
    [xml]$xml = Get-Content -LiteralPath $FilePath -Raw -Encoding UTF8
    $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $ns.AddNamespace('x', 'http://schemas.microsoft.com/winfx/2006/xaml')
    $nodes = $xml.SelectNodes('//*[@x:Key]', $ns)
    foreach ($node in $nodes) {
        $keyAttr = $node.Attributes['x:Key']
        if ($null -eq $keyAttr) {
            $keyAttr = $node.Attributes['Key', 'http://schemas.microsoft.com/winfx/2006/xaml']
        }
        if ($null -ne $keyAttr -and -not [string]::IsNullOrWhiteSpace($keyAttr.Value)) {
            $map[$keyAttr.Value] = $node.LocalName
        }
    }
    return $map
}

function Test-HasForbiddenEmoji {
    param([string]$Text)
    # U+1F300..U+1FAFF (surrogate pairs) and U+2600..U+27BF (BMP dingbats/misc symbols)
    for ($i = 0; $i -lt $Text.Length; $i++) {
        $ch = [int][char]$Text[$i]
        if ($ch -ge 0x2600 -and $ch -le 0x27BF) {
            return ('U+{0:X4}' -f $ch)
        }
        if ([char]::IsHighSurrogate($Text[$i]) -and ($i + 1) -lt $Text.Length -and [char]::IsLowSurrogate($Text[$i + 1])) {
            $cp = [char]::ConvertToUtf32($Text[$i], $Text[$i + 1])
            $i++
            if ($cp -ge 0x1F300 -and $cp -le 0x1FAFF) {
                return ('U+{0:X4}' -f $cp)
            }
        }
    }
    return $null
}

# ==============================================================================
# Rule 1: Token parity across ALL Themes/Tokens.*.xaml dictionaries (baseline: Safehouse)
# ==============================================================================
$safehouseTokenPath = Join-Path $desktopRoot 'Themes\Tokens.Safehouse.xaml'
$cedaTokenPath = Join-Path $desktopRoot 'Themes\Tokens.Ceda.xaml'

if (-not (Test-Path $safehouseTokenPath)) {
    Add-Violation 'R1-TokenParity' $safehouseTokenPath 'Missing Themes/Tokens.Safehouse.xaml'
}
if (-not (Test-Path $cedaTokenPath)) {
    Add-Violation 'R1-TokenParity' $cedaTokenPath 'Missing Themes/Tokens.Ceda.xaml'
}

$allTokenFiles = Get-ChildItem -Path (Join-Path $desktopRoot 'Themes') -Filter 'Tokens.*.xaml' -File -ErrorAction SilentlyContinue | Sort-Object Name
$safehouseKeys = @{}
if (Test-Path $safehouseTokenPath) {
    try {
        $safehouseKeys = Get-XamlKeysAndTypes $safehouseTokenPath
    } catch {
        Add-Violation 'R1-TokenParity' $safehouseTokenPath "Failed to parse token XAML: $($_.Exception.Message)"
    }

    foreach ($tf in $allTokenFiles) {
        $tokenText = Get-Content -LiteralPath $tf.FullName -Raw -Encoding UTF8
        if ($tokenText -match '\{DynamicResource\b') {
            Add-Violation 'R1-TokenLiteralOnly' $tf.FullName 'DynamicResource is forbidden inside Tokens.*.xaml'
        }

        if ($tf.FullName -ieq $safehouseTokenPath) {
            continue
        }

        try {
            $themeKeys = Get-XamlKeysAndTypes $tf.FullName
            foreach ($k in $safehouseKeys.Keys) {
                if (-not $themeKeys.ContainsKey($k)) {
                    Add-Violation 'R1-TokenParity' $tf.FullName "Key '$k' exists in Safehouse but missing in $($tf.Name)"
                } elseif ($themeKeys[$k] -ne $safehouseKeys[$k]) {
                    Add-Violation 'R1-TokenParity' $tf.FullName "Key '$k' type mismatch: Safehouse=$($safehouseKeys[$k]), $($tf.Name)=$($themeKeys[$k])"
                }
            }
            foreach ($k in $themeKeys.Keys) {
                if (-not $safehouseKeys.ContainsKey($k)) {
                    Add-Violation 'R1-TokenParity' $tf.FullName "Extra key '$k' exists in $($tf.Name) but missing in Safehouse"
                }
            }
        } catch {
            Add-Violation 'R1-TokenParity' $tf.FullName "Failed to parse token XAML: $($_.Exception.Message)"
        }
    }
}

if ($Stage -eq 'Strict') {
    $legacyThemePath = Join-Path $desktopRoot 'Themes\SafehouseTheme.xaml'
    if (Test-Path $legacyThemePath) {
        Add-Violation 'R1-LegacyCleanup' $legacyThemePath 'Legacy Themes/SafehouseTheme.xaml must be removed in Strict stage'
    }
    if ($safehouseKeys.Count -eq 0) {
        Add-Violation 'R1-TokenParity' $safehouseTokenPath 'Strict stage requires populated theme token keys'
    }
}

# ==============================================================================
# Rule 1b: Language parity across Themes/Strings.*.xaml (baseline: Strings.zh-CN.xaml)
# ==============================================================================
$zhLangPath = Join-Path $desktopRoot 'Themes\Strings.zh-CN.xaml'
$enLangPath = Join-Path $desktopRoot 'Themes\Strings.en-US.xaml'
if (-not (Test-Path $zhLangPath)) {
    Add-Violation 'R1-LangParity' $zhLangPath 'Missing Themes/Strings.zh-CN.xaml'
}
if (-not (Test-Path $enLangPath)) {
    Add-Violation 'R1-LangParity' $enLangPath 'Missing Themes/Strings.en-US.xaml'
}

$allLangFiles = Get-ChildItem -Path (Join-Path $desktopRoot 'Themes') -Filter 'Strings.*.xaml' -File -ErrorAction SilentlyContinue | Sort-Object Name
if (Test-Path $zhLangPath) {
    $zhKeys = @{}
    try {
        $zhKeys = Get-XamlKeysAndTypes $zhLangPath
    } catch {
        Add-Violation 'R1-LangParity' $zhLangPath "Failed to parse language XAML: $($_.Exception.Message)"
    }

    foreach ($lf in $allLangFiles) {
        $langText = Get-Content -LiteralPath $lf.FullName -Raw -Encoding UTF8
        if ($langText -match '\{DynamicResource\b') {
            Add-Violation 'R1-LangLiteralOnly' $lf.FullName 'DynamicResource is forbidden inside Strings.*.xaml'
        }

        if ($lf.FullName -ieq $zhLangPath) {
            continue
        }

        try {
            $langKeys = Get-XamlKeysAndTypes $lf.FullName
            foreach ($k in $zhKeys.Keys) {
                if (-not $langKeys.ContainsKey($k)) {
                    Add-Violation 'R1-LangParity' $lf.FullName "Key '$k' exists in Strings.zh-CN.xaml but missing in $($lf.Name)"
                } elseif ($langKeys[$k] -ne $zhKeys[$k]) {
                    Add-Violation 'R1-LangParity' $lf.FullName "Key '$k' type mismatch: zh-CN=$($zhKeys[$k]), $($lf.Name)=$($langKeys[$k])"
                }
            }
            foreach ($k in $langKeys.Keys) {
                if (-not $zhKeys.ContainsKey($k)) {
                    Add-Violation 'R1-LangParity' $lf.FullName "Extra key '$k' exists in $($lf.Name) but missing in Strings.zh-CN.xaml"
                }
            }
        } catch {
            Add-Violation 'R1-LangParity' $lf.FullName "Failed to parse language XAML: $($_.Exception.Message)"
        }
    }
}

# ==============================================================================
# Collect all defined resource keys across App.xaml and Themes/**/*.xaml
# ==============================================================================
$definedKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
$allXamlFiles = Get-ChildItem -Path $desktopRoot -Recurse -Filter '*.xaml' | Where-Object {
    $_.FullName -notmatch '\\(bin|obj)\\'
}

foreach ($xf in $allXamlFiles) {
    $rel = [System.IO.Path]::GetRelativePath($desktopRoot, $xf.FullName).Replace('\', '/')
    if ($Stage -eq 'Strict' -and $rel -ieq 'Themes/SafehouseTheme.xaml') {
        continue
    }
    try {
        $keys = Get-XamlKeysAndTypes $xf.FullName
        foreach ($k in $keys.Keys) {
            [void]$definedKeys.Add($k)
        }
    } catch {
        Add-Violation 'R2-XamlParse' $xf.FullName "XML parse failed: $($_.Exception.Message)"
    }
}

# Determine which XAML files are subject to v3.0 strict lint in this stage
$lintedXamlFiles = $allXamlFiles | Where-Object {
    $rel = [System.IO.Path]::GetRelativePath($desktopRoot, $_.FullName).Replace('\', '/')
    if ($Stage -eq 'Strict') {
        return $true
    }
    # Draft stage: enforce strictly on v3.0 migrated/new directories & dictionaries, exempt legacy MainWindow.xaml and SafehouseTheme.xaml
    return ($rel -inotlike 'MainWindow.xaml') -and ($rel -inotlike 'Themes/SafehouseTheme.xaml')
}

# ==============================================================================
# Rule 2, 3, 4: DynamicResource definition check, StaticResource Brush/Color ban,
#               Hex literal ban, Effect / Forever / HexToBrush / Emoji bans
# ==============================================================================
foreach ($xf in $lintedXamlFiles) {
    $rel = [System.IO.Path]::GetRelativePath($desktopRoot, $xf.FullName).Replace('\', '/')
    $content = Get-Content -LiteralPath $xf.FullName -Raw -Encoding UTF8
    # Strip XML comments before scanning patterns
    $clean = [System.Text.RegularExpressions.Regex]::Replace($content, '<!--[\s\S]*?-->', '')

    $isTokenFile = $rel -imatch '^Themes/Tokens\.[^/]+\.xaml$'
    $isIconsFile = $rel -ieq 'Themes/Icons.xaml'
    $isAppXaml = $rel -ieq 'App.xaml'
    # Phase 2a mechanically-split legacy Views carry an explicit opt-in marker honored ONLY in Draft stage.
    # Strict stage ignores this marker completely and enforces 100% of rules on every XAML file.
    $isDraftLegacyView = ($Stage -eq 'Draft') -and ($content -match '<!--\s*verify-ui:phase2a-legacy\s*-->')

    # Rule 2a: Every {DynamicResource Key} must be defined
    $dynMatches = [System.Text.RegularExpressions.Regex]::Matches($clean, '\{DynamicResource\s+(?:ResourceKey=)?([A-Za-z0-9_.-]+)\s*\}')
    foreach ($m in $dynMatches) {
        $refKey = $m.Groups[1].Value
        if (-not $definedKeys.Contains($refKey)) {
            Add-Violation 'R2-DynamicResource' $xf.FullName "Undefined DynamicResource key '$refKey'"
        }
    }

    # Rule 2b: StaticResource Brush.* / Color.* forbidden outside Tokens.*.xaml
    if (-not $isTokenFile) {
        $staticBrushMatches = [System.Text.RegularExpressions.Regex]::Matches($clean, '\{StaticResource\s+(?:ResourceKey=)?((?:Brush|Color)\.[A-Za-z0-9_.-]+)\s*\}')
        foreach ($m in $staticBrushMatches) {
            Add-Violation 'R2-StaticBrushBan' $xf.FullName "Use DynamicResource instead of StaticResource for '$($m.Groups[1].Value)'"
        }
    }

    # Rule 2c: FocusVisualStyle must always use DynamicResource (prevents WPF UnsetValue crash on runtime MergedDictionaries swaps)
    $staticFocusMatches = [System.Text.RegularExpressions.Regex]::Matches(
        $clean,
        '(?:FocusVisualStyle\s*=\s*"|Property\s*=\s*"FocusVisualStyle"\s+Value\s*=\s*")\{StaticResource\s+([^}]+)\}"')
    foreach ($m in $staticFocusMatches) {
        Add-Violation 'R2-DynamicFocusVisual' $xf.FullName "FocusVisualStyle must use DynamicResource instead of StaticResource ('$($m.Groups[1].Value)')"
    }

    # Rule 2e: FontSize.* must always use DynamicResource so runtime custom font scaling updates every view seamlessly
    $staticFontMatches = [System.Text.RegularExpressions.Regex]::Matches($clean, '\{StaticResource\s+(?:ResourceKey=)?(FontSize\.[A-Za-z0-9_.-]+)\s*\}')
    foreach ($m in $staticFontMatches) {
        Add-Violation 'R2-DynamicFontSize' $xf.FullName "Use DynamicResource instead of StaticResource for '$($m.Groups[1].Value)'"
    }

    if ($isDraftLegacyView) {
        continue
    }

    # Rule 3: Hex literals forbidden outside Tokens.*.xaml and Icons.xaml
    if (-not $isTokenFile -and -not $isIconsFile) {
        $hexMatches = [System.Text.RegularExpressions.Regex]::Matches($clean, '#[0-9A-Fa-f]{6,8}\b')
        if ($hexMatches.Count -gt 0) {
            $sample = ($hexMatches | Select-Object -First 3 | ForEach-Object { $_.Value }) -join ', '
            Add-Violation 'R3-HexLiteral' $xf.FullName "Found $($hexMatches.Count) hex literal(s) ($sample); use theme Brush.* tokens"
        }
    }

    # Rule 4a: Effects forbidden everywhere
    if ($clean -match '<\s*(?:DropShadowEffect|BlurEffect)\b|\.\s*Effect\s*>|\sEffect\s*=') {
        Add-Violation 'R4-NoEffect' $xf.FullName 'WPF Effect / DropShadowEffect / BlurEffect is forbidden (use ElevationBorder)'
    }

    # Rule 4b: Infinite animations forbidden
    if ($clean -match 'RepeatBehavior\s*=\s*"Forever"') {
        Add-Violation 'R4-NoForeverAnim' $xf.FullName 'RepeatBehavior="Forever" is forbidden'
    }

    # Rule 4c: HexToBrush forbidden (exempt App.xaml converter declaration during Draft stage)
    if ($clean -match '\bHexToBrush\b' -and -not ($Stage -eq 'Draft' -and $isAppXaml)) {
        Add-Violation 'R4-NoHexToBrush' $xf.FullName 'HexToBrush is forbidden (use Tone + Badge / DynamicResource)'
    }

    # Rule 4d: Emoji codepoints forbidden in migrated XAML
    $emoji = Test-HasForbiddenEmoji $clean
    if ($null -ne $emoji) {
        Add-Violation 'R4-NoEmoji' $xf.FullName "Forbidden Emoji/symbol codepoint detected ($emoji); use Icon.* Geometry"
    }
}

# Strict stage additional C# checks (Emoji & Hex color literals in ViewModels)
if ($Stage -eq 'Strict') {
    $csFiles = Get-ChildItem -Path $desktopRoot -Recurse -Filter '*.cs' | Where-Object {
        $_.FullName -notmatch '\\(bin|obj)\\'
    }
    foreach ($cf in $csFiles) {
        $text = Get-Content -LiteralPath $cf.FullName -Raw -Encoding UTF8
        $emoji = Test-HasForbiddenEmoji $text
        if ($null -ne $emoji) {
            Add-Violation 'R4-NoEmojiCs' $cf.FullName "Forbidden Emoji/symbol codepoint detected ($emoji)"
        }
        $relCs = [System.IO.Path]::GetRelativePath($desktopRoot, $cf.FullName).Replace('\', '/')
        if ($relCs -imatch '^ViewModels/' -and $relCs -inotlike '*DemoData.cs') {
            $hexCs = [System.Text.RegularExpressions.Regex]::Matches($text, '"#[0-9A-Fa-f]{6,8}"')
            if ($hexCs.Count -gt 0) {
                Add-Violation 'R3-HexInVm' $cf.FullName "Found $($hexCs.Count) hex color literal(s) in ViewModel; use Tone enum"
            }
        }
    }
}

# ==============================================================================
# Rule 2d: No cross-sibling StaticResource references inside Themes/Controls/*.xaml
# ==============================================================================
$controlDir = Join-Path $desktopRoot 'Themes\Controls'
if (Test-Path $controlDir) {
    $siblingControlFiles = Get-ChildItem -Path $controlDir -Filter '*.xaml' -File | Where-Object { $_.Name -ine '_All.xaml' }
    $controlKeyOwners = @{}
    foreach ($cf in $siblingControlFiles) {
        try {
            $keys = Get-XamlKeysAndTypes $cf.FullName
            foreach ($k in $keys.Keys) {
                $controlKeyOwners[$k] = $cf.Name
            }
        } catch {
            # XML errors already reported by R2-XamlParse
        }
    }

    foreach ($cf in $siblingControlFiles) {
        $rawText = Get-Content -LiteralPath $cf.FullName -Raw -Encoding UTF8
        $cleanText = [System.Text.RegularExpressions.Regex]::Replace($rawText, '<!--[\s\S]*?-->', '')
        $staticRefs = [System.Text.RegularExpressions.Regex]::Matches($cleanText, '\{StaticResource\s+(?:ResourceKey=)?([A-Za-z0-9_.-]+)\s*\}')
        foreach ($sr in $staticRefs) {
            $refKey = $sr.Groups[1].Value
            if ($controlKeyOwners.ContainsKey($refKey) -and $controlKeyOwners[$refKey] -ine $cf.Name) {
                Add-Violation 'R2-NoCrossSiblingStatic' $cf.FullName "Cross-sibling StaticResource '$refKey' is defined in sibling '$($controlKeyOwners[$refKey])'; promote to Metrics.xaml or use DynamicResource"
            }
        }
    }
}

# ==============================================================================
# Rule 5: AncestorType=Window DataContext.XxxCommand bindings must exist on MainViewModel
# ==============================================================================
$vmCommandSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
$vmFiles = Get-ChildItem -Path (Join-Path $desktopRoot 'ViewModels') -Filter 'MainViewModel*.cs'
foreach ($vf in $vmFiles) {
    $vmText = Get-Content -LiteralPath $vf.FullName -Raw -Encoding UTF8
    # Match [RelayCommand] (with optional args) followed by method declaration
    $cmdMatches = [System.Text.RegularExpressions.Regex]::Matches(
        $vmText,
        '\[RelayCommand(?:\([^\]]*\))?\]\s*(?:\[[^\]]+\]\s*)*(?:public|private|internal|protected)?\s*(?:async\s+)?[\w<>\?\.]+\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(')
    foreach ($cm in $cmdMatches) {
        $methodName = $cm.Groups['name'].Value
        if ($methodName.EndsWith('Async', [System.StringComparison]::Ordinal)) {
            $methodName = $methodName.Substring(0, $methodName.Length - 5)
        }
        [void]$vmCommandSet.Add("${methodName}Command")
        if ($cm.Value -match 'IncludeCancelCommand\s*=\s*true') {
            [void]$vmCommandSet.Add("${methodName}CancelCommand")
        }
    }
    # Match explicit ICommand / IRelayCommand properties
    $propCmdMatches = [System.Text.RegularExpressions.Regex]::Matches(
        $vmText,
        'public\s+(?:[\w<>\?\.]*Command[\w<>\?\.]*)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*Command)\b')
    foreach ($pm in $propCmdMatches) {
        [void]$vmCommandSet.Add($pm.Groups['name'].Value)
    }
}

foreach ($xf in $allXamlFiles) {
    $content = Get-Content -LiteralPath $xf.FullName -Raw -Encoding UTF8
    $clean = [System.Text.RegularExpressions.Regex]::Replace($content, '<!--[\s\S]*?-->', '')
    $bindingMatches = [System.Text.RegularExpressions.Regex]::Matches(
        $clean,
        '\{Binding\s+[^}]*DataContext\.(?<cmd>[A-Za-z_][A-Za-z0-9_]*Command)\b[^}]*AncestorType\s*=\s*(?:\{x:Type\s+)?Window\}?[^}]*\}')
    foreach ($bm in $bindingMatches) {
        $cmdName = $bm.Groups['cmd'].Value
        if (-not $vmCommandSet.Contains($cmdName)) {
            Add-Violation 'R5-WindowCommand' $xf.FullName "Window DataContext command '$cmdName' does not exist on MainViewModel"
        }
    }
}

# ==============================================================================
# Report
# ==============================================================================
Write-Host "verify-ui.ps1 [Stage=$Stage] scanned $($lintedXamlFiles.Count) XAML file(s), $($definedKeys.Count) resource key(s), $($vmCommandSet.Count) MainViewModel command(s)."
if ($violations.Count -gt 0) {
    Write-Host "FAILED with $($violations.Count) violation(s):" -ForegroundColor Red
    foreach ($v in $violations) {
        Write-Host "  - $v" -ForegroundColor Red
    }
    exit 1
}

Write-Host "PASS: 0 violations." -ForegroundColor Green
exit 0
