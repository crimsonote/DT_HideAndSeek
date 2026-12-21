# check-language.ps1 —— 语言表静态检查
#
# 用法：powershell -ExecutionPolicy Bypass -File tools\check-language.ps1
# 退出码非 0 表示有 FAIL。WARN 不影响退出码。
#
# 检查项（都是“会静默出错”的那一类）：
#   结构      —— JSON 合法、version = 1、language / entries 存在
#   重复键    —— JSON 允许同名键，解析器只会留下最后一个，前面的翻译静默消失
#   空值      —— 空文本等于没有翻译，运行时会被当成缺列
#   乱码哨兵  —— 无 BOM / 编码错乱时中文会变成“鍋”“锛”这类典型乱码
#   键存在    —— 代码里 LanguageText.T("键")（以及 CommandFeature 的本地 T 包装）
#                引用的键必须在语言文件里存在，否则运行时只能显示 [missing:键]
#   键集      —— 每种语言的键必须完全一致，缺一个就会静默回退到别的语言
#   占位符    —— 同一个键的 {0} / {name} 在所有语言里必须一致，否则翻译会少参数

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$script:fail = 0
$script:warn = 0

function Fail([string]$m) { Write-Host ("[FAIL] " + $m) -ForegroundColor Red;    $script:fail++ }
function Warn([string]$m) { Write-Host ("[WARN] " + $m) -ForegroundColor Yellow; $script:warn++ }
function Ok([string]$m)   { Write-Host ("[ ok ] " + $m) -ForegroundColor Green }

function ReadText([string]$path) {
    return [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
}

# ── 语言文件 ─────────────────────────────────────────────────────────
$langDir = Join-Path $root 'lang'
$langFiles = @(Get-ChildItem $langDir -Recurse -File -Filter *.json -ErrorAction SilentlyContinue)
Write-Host ("检查 " + $langFiles.Count + " 个语言文件`n")

if ($langFiles.Count -eq 0) {
    Fail "没有找到语言文件（lang\*.json）"
}

# 每个语言代码 → 键 → 文本
$tables = @{}

# 在原始 JSON 文本里找同一对象内的重复属性名。
# 不用 ConvertFrom-Json：它不报重复，只保留最后一个（正是要抓的静默错误）。
function Get-DuplicateKeys([string] $text) {
    $dups  = New-Object System.Collections.Generic.List[string]
    $sets  = New-Object System.Collections.Stack
    $i = 0
    while ($i -lt $text.Length) {
        $c = $text[$i]
        if ($c -eq '"') {
            $sb = New-Object System.Text.StringBuilder
            $i++
            while ($i -lt $text.Length) {
                $ch = $text[$i]
                if ($ch -eq '\') {
                    [void]$sb.Append($text[$i]); $i++
                    if ($i -lt $text.Length) { [void]$sb.Append($text[$i]); $i++ }
                    continue
                }
                if ($ch -eq '"') { $i++; break }
                [void]$sb.Append($ch); $i++
            }
            $j = $i
            while ($j -lt $text.Length -and [char]::IsWhiteSpace($text[$j])) { $j++ }
            if ($j -lt $text.Length -and $text[$j] -eq ':' -and $sets.Count -gt 0) {
                $set = $sets.Peek()
                if ($null -ne $set) {
                    $name = $sb.ToString()
                    if ($set.Contains($name)) { $dups.Add($name) } else { [void]$set.Add($name) }
                }
            }
            continue
        }
        if ($c -eq '{') { $sets.Push((New-Object 'System.Collections.Generic.HashSet[string]')) }
        elseif ($c -eq '}') { if ($sets.Count -gt 0) { [void]$sets.Pop() } }
        $i++
    }
    return $dups
}

# 典型乱码哨兵：UTF-8 被按 GBK 解读时出现的组合，以及替换字符。
$sentinel = @('鍋', '锛', '銆', '鈥', '鐨', '鏄', '浣', '璇', '绯', '绾', [string][char]0xFFFD, 'ï¿½', 'ã€', 'æ–', 'ç³')

foreach ($f in $langFiles) {
    $rel  = $f.FullName.Replace($root + '\', '')
    $raw  = ReadText $f.FullName
    $doc  = $null
    try {
        $doc = $raw | ConvertFrom-Json
    }
    catch {
        Fail ($rel + " 不是合法 JSON：" + $_.Exception.Message)
        continue
    }

    if ($null -eq $doc -or $doc -isnot [pscustomobject]) {
        Fail ($rel + " 根节点必须是对象")
        continue
    }

    $isInt = $doc.version -is [int] -or $doc.version -is [long] -or $doc.version -is [int64]
    if (-not $isInt -or $doc.version -ne 1) {
        Fail ($rel + " 的 version 必须是整数 1（运行时非 1 会整份跳过）")
    }

    if ([string]::IsNullOrWhiteSpace([string]$doc.language)) {
        Fail ($rel + " 缺少 language")
        continue
    }

    $language = [string]$doc.language
    $expected = [System.IO.Path]::GetFileNameWithoutExtension($f.Name)
    if ($language -ne $expected) {
        Warn ($rel + " 声明的 language 是 " + $language + "，与文件名 " + $expected + " 不同")
    }

    $dups = @(Get-DuplicateKeys $raw)
    if ($dups.Count -gt 0) {
        Fail ($rel + " 有重复键：" + (($dups | Select-Object -Unique) -join ', '))
    }

    $hits = @($sentinel | Where-Object { $raw.Contains($_) })
    if ($hits.Count -gt 0) {
        Fail ($rel + " 含乱码哨兵：" + ($hits -join ' '))
    }

    if ($null -eq $doc.entries -or $doc.entries -isnot [pscustomobject]) {
        Fail ($rel + " 缺少 entries 对象")
        continue
    }

    $table = @{}
    $empty = @()
    $bad   = @()
    foreach ($p in $doc.entries.PSObject.Properties) {
        if ($p.Value -isnot [string]) {
            $bad += $p.Name
            continue
        }
        if ([string]::IsNullOrWhiteSpace([string]$p.Value)) {
            $empty += $p.Name
            continue
        }
        $table[$p.Name] = [string]$p.Value
    }

    if ($empty.Count -gt 0) {
        Fail ($rel + " 有空值：" + ($empty -join ', '))
    }
    if ($bad.Count -gt 0) {
        Fail ($rel + " 的值不是字符串：" + ($bad -join ', '))
    }

    # 同一语言可以分散在多个文件里（运行时是逐层合并），这里也合并而不是覆盖。
    if (-not $tables.ContainsKey($language)) { $tables[$language] = @{} }
    $target = $tables[$language]
    foreach ($k in $table.Keys) { $target[$k] = $table[$k] }
    Ok ($rel + "：" + $table.Count + " 条（" + $language + "）")
}

# ── 代码里引用的键 ───────────────────────────────────────────────────
$allKeys = @{}
foreach ($table in $tables.Values) {
    foreach ($k in $table.Keys) { $allKeys[$k] = $true }
}

$csFiles = @(Get-ChildItem $root -Recurse -Filter *.cs -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' })

$used   = @{}
$sites  = 0

foreach ($f in $csFiles) {
    $lines = (ReadText $f.FullName) -split "`r?`n"
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]

        # ① LanguageText.T(<可选 playerId>, "键", ...)
        foreach ($m in [regex]::Matches($line, 'LanguageText\.T\(\s*(?:[^,]+,\s*)?"([^"]+)"\s*(?=[,)])')) {
            $key = $m.Groups[1].Value
            $used[$key] = @($used[$key]) + ($f.Name + ':' + ($i + 1))
            $sites++
        }

        # ② CommandFeature 的本地包装 T(<playerId>, "键", ...)
        if ($f.Name -eq 'CommandFeature.cs') {
            foreach ($m in [regex]::Matches($line, '(?<![A-Za-z0-9_])T\(\s*(?:[^,]+,\s*)"([^"]+)"\s*(?=[,)])')) {
                $key = $m.Groups[1].Value
                $used[$key] = @($used[$key]) + ($f.Name + ':' + ($i + 1))
                $sites++
            }
        }
    }
}

$missing = @($used.Keys | Where-Object { -not $allKeys.ContainsKey($_) })
if ($missing.Count -eq 0) {
    Ok ("键存在：" + $sites + " 处引用、" + $used.Count + " 个键，全部能在语言文件里找到")
}
else {
    foreach ($k in ($missing | Sort-Object)) {
        Fail ("代码引用了不存在的键 " + $k + "（" + (($used[$k] | Select-Object -First 3) -join ', ') + "）")
    }
}

# ── 键集与占位符一致性（全部语言）────────────────────────────────────
# 有一种语言缺键，玩家切到它就会静默回退到别的语言；占位符不一致则会显示 {0} 原文
# 或抛 FormatException。两者都必须 FAIL，不能只 WARN。
function Get-Placeholders([string] $text) {
    return @([regex]::Matches($text, '\{[^{}]+\}') | ForEach-Object { $_.Value } | Sort-Object -Unique)
}

if ($tables.Count -gt 0) {
    $reference = if ($tables.ContainsKey('zh')) { 'zh' } else { @($tables.Keys | Sort-Object)[0] }
    $refTable = $tables[$reference]

    $keyFail = 0
    $placeholderFail = 0

    foreach ($language in @($tables.Keys | Sort-Object)) {
        if ($language -eq $reference) { continue }
        $table = $tables[$language]

        foreach ($k in $refTable.Keys) {
            if (-not $table.ContainsKey($k)) {
                Fail ($language + " 缺键：" + $k + "（参照 " + $reference + "）")
                $keyFail++
            }
        }
        foreach ($k in $table.Keys) {
            if (-not $refTable.ContainsKey($k)) {
                Fail ($language + " 多出键：" + $k + "（参照 " + $reference + " 没有）")
                $keyFail++
            }
        }

        foreach ($k in $refTable.Keys) {
            if (-not $table.ContainsKey($k)) { continue }
            $a = (Get-Placeholders $refTable[$k]) -join ','
            $b = (Get-Placeholders $table[$k]) -join ','
            if ($a -ne $b) {
                Fail ("占位符不一致 " + $k + "：" + $reference + "=[" + $a + "] " + $language + "=[" + $b + "]")
                $placeholderFail++
            }
        }
    }

    if ($keyFail -eq 0) {
        Ok ("键集一致：" + $tables.Count + " 种语言都是 " + $refTable.Count + " 个键")
    }
    if ($placeholderFail -eq 0) {
        Ok ("占位符：" + $tables.Count + " 种语言的同名键占位符一致")
    }
}

# ── 汇总 ────────────────────────────────────────────────────────────
Write-Host ""
if ($script:fail -eq 0) {
    Write-Host ("通过：" + $script:warn + " 个 WARN，0 个 FAIL") -ForegroundColor Green
    exit 0
}
Write-Host ("失败：" + $script:fail + " 个 FAIL，" + $script:warn + " 个 WARN") -ForegroundColor Red
exit 1
