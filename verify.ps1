# verify.ps1 —— 提交 / 构建前的静态检查（纯文本，不需要 Roslyn）
#
# 用法：pwsh -File verify.ps1
# 退出码非 0 表示有 FAIL。WARN 不影响退出码。
#
# 这些检查都是"实际踩过的坑"沉淀下来的：
#   BOM          —— 无 BOM 时 Roslyn 按 GBK 读源码，中文在编译期就已损坏且无警告
#   版本一致性   —— tag 与代码版本不符会让"回退到正式版本"失去意义
#   段名唯一     —— 重复段名会让 PatchLoader 抛异常、整个插件不加载
#   违规 Bind    —— AGENTS.md 要求配置一律走 [ConfigField] 自动绑定
#   迁移表对照   —— 段重命名时漏搬某个键，用户定制会静默回落到默认值（v16 踩过）
#   死配置       —— 声明了但代码从不读的 [ConfigField] 会出现在 DT CONFIG 里骗人

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

$script:fail = 0
$script:warn = 0
function Fail([string]$m) { Write-Host ("[FAIL] " + $m) -ForegroundColor Red;    $script:fail++ }
function Warn([string]$m) { Write-Host ("[WARN] " + $m) -ForegroundColor Yellow; $script:warn++ }
function Ok([string]$m)   { Write-Host ("[ ok ] " + $m) -ForegroundColor Green }

function ReadText([string]$path) { return [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8) }

$cs = @(Get-ChildItem $root -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\obj\\' })
Write-Host ("检查 " + $cs.Count + " 个 .cs 文件`n")

# ── 1) BOM ───────────────────────────────────────────────────────────
$noBom = @()
foreach ($f in $cs) {
    $b = [System.IO.File]::ReadAllBytes($f.FullName)
    if (-not ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF)) {
        $noBom += $f.FullName.Replace($root + '\', '')
    }
}
if ($noBom.Count -eq 0) { Ok ("BOM：全部 " + $cs.Count + " 个 .cs 都带 UTF-8 BOM") }
else { Fail ("BOM 缺失：" + ($noBom -join ', ')) }

# ── 1b) 行尾（工作区必须 CRLF）─────────────────────────────────────────
# .gitattributes 声明 text：仓库内 LF、检出 CRLF。用工具（编辑器 / write 类 API）
# 写出的文件常是 LF 或混合行尾 —— 提交时 git 会转换，但工作区不一致会让
# 下一次 git touch 产生"全文件 diff"噪音。这里只 WARN，不阻塞提交。
$eolBad = @()
Get-ChildItem $PSScriptRoot -Recurse -File -Include *.cs, *.ps1, *.md, *.csproj, *.json |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } | ForEach-Object {
        $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
        $bareLf = 0
        for ($i = 0; $i -lt $bytes.Length; $i++) {
            if ($bytes[$i] -eq 10 -and ($i -eq 0 -or $bytes[$i - 1] -ne 13)) { $bareLf++ }
        }
        if ($bareLf -gt 0) { $eolBad += ($_.Name + "（裸 LF " + $bareLf + "）") }
    }
if ($eolBad.Count -eq 0) { Ok "行尾：全部 CRLF" }
else { Warn ("行尾不是 CRLF（工作区应为 CRLF）：" + (($eolBad | Select-Object -First 8) -join ', ')) }
# ── 2) 版本一致性（Plugin.cs / csproj / 最近 tag）─────────────────────
$pluginTxt = ReadText (Join-Path $root 'Plugin.cs')
$csprojTxt = ReadText (Join-Path $root 'HideAndSeek.csproj')
$pluginVer = ([regex]::Match($pluginTxt, 'Version\s*=\s*"([^"]+)"')).Groups[1].Value
$csprojVer = ([regex]::Match($csprojTxt, '<Version>([^<]+)</Version>')).Groups[1].Value

if ($pluginVer -and $pluginVer -eq $csprojVer) { Ok ("版本一致：Plugin.cs 与 csproj 都是 " + $pluginVer) }
else { Fail ("版本不一致：Plugin.cs=" + $pluginVer + "  csproj=" + $csprojVer) }

# ⚠️ 别把这段简化回 `$tag = (& git ... 2>$null)`：
#    本脚本开头设了 $ErrorActionPreference = 'Stop'，而在 Windows PowerShell 5.1 下，
#    原生命令写 stderr 会变成**终止错误** —— `git describe --exact-match` 在"没有匹配 tag"
#    时正是写 stderr，于是本该走下面 WARN 分支的情况会让脚本直接崩在这一行
#    （PS 7 / pwsh 下不会，所以只在没装 pwsh 的机器上暴露）。
#    这里临时把 ErrorActionPreference 降级，并用 $LASTEXITCODE 判成败。
$prevEap = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
$tag = & git -C $root describe --tags --exact-match 2>$null
$tagExit = $LASTEXITCODE
$ErrorActionPreference = $prevEap

if ($tagExit -eq 0 -and $tag) {
    $tagVer = $tag -replace '^v', ''
    if ($tagVer -eq $pluginVer) { Ok ("当前提交已被 " + $tag + " 标记，与代码版本相符") }
    else { Fail ("tag " + $tag + " 与代码版本 " + $pluginVer + " 不符") }
} else {
    Warn "当前提交没有 exact-match tag（工作树处于两个 tag 之间，产物自称的版本号不可追溯）"
}

# ── 3) 段名唯一 ──────────────────────────────────────────────────────
$sections = @()
foreach ($f in $cs) {
    foreach ($m in [regex]::Matches((ReadText $f.FullName), '\[PatchFeature\(\s*(?:section:\s*)?"([^"]+)"')) {
        $sections += $m.Groups[1].Value
    }
}
$dup = @($sections | Group-Object | Where-Object { $_.Count -gt 1 })
if ($dup.Count -eq 0) { Ok ("段名唯一：" + $sections.Count + " 个 [PatchFeature] 段名无重复") }
else { Fail ("段名重复：" + (($dup | ForEach-Object { $_.Name }) -join ', ') + "（PatchLoader 会抛异常，整个插件不加载）") }

# ── 4) 违规 Config.Bind（AGENTS.md：Features/ 与 Console/ 下禁止手写）──
$badBind = @()
foreach ($f in $cs) {
    if ($f.FullName -match '\\Core\\') { continue }
    if ((ReadText $f.FullName) -match 'Config\s*\.\s*Bind') { $badBind += $f.FullName.Replace($root + '\', '') }
}
if ($badBind.Count -eq 0) { Ok "无手写 Config.Bind（Features/ 与 Console/ 下）" }
else { Fail ("手写 Config.Bind：" + ($badBind -join ', ')) }

# ── 5) 迁移表对照：段重命名的功能，每个 [ConfigField] 都要有搬迁条目 ──
$cmdFeature = Join-Path $root 'Features\Rule\CommandFeature.cs'
$migration = Join-Path $root 'Core\ConfigMigration.cs'
if ((Test-Path $cmdFeature) -and (Test-Path $migration)) {
    $fields = @()
    foreach ($m in [regex]::Matches((ReadText $cmdFeature), 'public\s+static\s+ConfigEntry<[^>]+>\s+(\w+)\s*;')) {
        $fields += $m.Groups[1].Value
    }
    $moved = @()
    foreach ($m in [regex]::Matches((ReadText $migration), 'CommandFeature\.(\w+)')) {
        $moved += $m.Groups[1].Value
    }
    $missing = @($fields | Where-Object { $moved -notcontains $_ })
    if ($missing.Count -eq 0) { Ok ("迁移表对照：[Command] 的 " + $fields.Count + " 个配置项都有搬迁条目") }
    else { Fail ("迁移表漏搬：" + ($missing -join ', ') + "（用户在这些键上的定制会静默回落到默认值）") }

    $extra = @($moved | Where-Object { $fields -notcontains $_ })
    if ($extra.Count -gt 0) { Fail ("迁移表指向了不存在的配置项：" + ($extra -join ', ')) }
}

# ── 6) 补丁嵌套层级：带 [HarmonyPatch] 的补丁类必须只嵌一层 ──────────
# PatchLoader 用 GetNestedTypes() 只扫一层，Harmony.PatchAll(Type) 也只处理该类型声明的
# 方法 —— 二级嵌套的补丁类**永远不会挂载**，而且日志里的「失败 0」不会反映
#（FailedCount++ 只统计已扫到的那一层）。实机踩过：FuseboxRevealFeature 的
# BecomeBlackHook 嵌在 SendHook 里面，导致"黑方看不到电箱"一直存在且毫无日志。
$deep = @()
foreach ($f in $cs) {
    # 必须先把 ReadText 的结果落到变量再用 -split 拆 ——
    # 写成 `ReadText $f.FullName -split "..."` 的话，PowerShell 会把 -split 当成
    # ReadText 的**参数名**（函数调用后面的 -xxx 一律解析为参数），于是 $lines 是
    # 整个文件的一个字符串、循环只跑一次、往后几行找 class 永远找不到 ——
    # 检查会静默通过（假阴性，实测造个 L2 也不报）。
    $text = ReadText $f.FullName
    $lines = $text -split "`r?`n"
    $depth = 0
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        if ($line -match '\[HarmonyPatch\(') {
            # 只看"类级"的 [HarmonyPatch]（后面几行内跟 class）；方法级的不算。
            #
            # 阈值 1 是**类嵌套层数**，不是大括号总数 —— 本仓库统一用 block-scoped
            # namespace（`namespace X { ... }`），它自己占一层，所以：
            #   namespace(1) + 功能类(2) + 补丁类 ⇒ 遇到 [HarmonyPatch] 时 depth == 2 ✅
            #   namespace(1) + 功能类(2) + 补丁类(3) + 再套一层 ⇒ depth == 3 ❌ 报错
            # 若将来改成 file-scoped namespace（`namespace X;`），这里要跟着减 1。
            for ($j = $i + 1; $j -le [Math]::Min($i + 4, $lines.Count - 1); $j++) {
                if ($lines[$j] -match '^\s*(internal|private|public)?\s*static\s+class\s+(\w+)') {
                    if ($depth -gt 2) { $deep += ($f.Name + " 的 " + $Matches[2] + "（嵌套深度 " + ($depth - 1) + "，上限 1）") }
                    break
                }
                if ($lines[$j] -match '\[Harmony(Prefix|Postfix|Transpiler|Finalizer)\]') { break }
            }
        }
        $depth += ([regex]::Matches($line, '\{')).Count
        $depth -= ([regex]::Matches($line, '\}')).Count
    }
}
if ($deep.Count -eq 0) { Ok "补丁嵌套层级：所有带 [HarmonyPatch] 的补丁类都只嵌一层" }
else { Fail ("有二级嵌套的补丁类（永远不会挂载）：" + ($deep -join '；')) }

# ── 7) 死配置：声明了但全仓没有第二处引用 ────────────────────────────
function StripComments([string]$t) {
    $t = [regex]::Replace($t, '(?m)^\s*///?.*$', '')
    $t = [regex]::Replace($t, '//.*$', '')
    return $t
}

$dead = @()
foreach ($f in $cs) {
    $txt = ReadText $f.FullName
    foreach ($m in [regex]::Matches($txt, '\[ConfigField\([^\]]*\)\]\s*\r?\n\s*public\s+static\s+ConfigEntry<[^>]+>\s+(\w+)\s*;')) {
        $name = $m.Groups[1].Value
        $count = 0
        foreach ($g in $cs) {
            $t = StripComments (ReadText $g.FullName)
            $count += ([regex]::Matches($t, '\b' + [regex]::Escape($name) + '\b')).Count
        }
        if ($count -le 1) { $dead += ($f.Name + "::" + $name) }
    }
}
if ($dead.Count -eq 0) { Ok "无死配置（每个 [ConfigField] 都至少被读一次）" }
else { Warn ("疑似死配置（声明了但代码从不读）：" + ($dead -join ', ')) }

# ── 8) 语言表：JSON 结构、重复键、空值、乱码、代码引用的键 ────────────
# 语言文件是运行期才读的，键写错不会编译失败，只会静默显示 [missing:键]。
$langCheck = Join-Path $root 'tools\check-language.ps1'
if (Test-Path $langCheck) {
    & $langCheck
    if ($LASTEXITCODE -ne 0) { Fail "语言表检查未通过（见上方 [FAIL] 行）" }
    else { Ok "语言表检查通过（tools\check-language.ps1）" }
}
else { Warn "缺少 tools\check-language.ps1，跳过语言表检查" }

Write-Host ""
if ($script:fail -eq 0) {
    Write-Host ("通过：" + $script:warn + " 个 WARN，0 个 FAIL") -ForegroundColor Green
    exit 0
}
Write-Host ("失败：" + $script:fail + " 个 FAIL，" + $script:warn + " 个 WARN") -ForegroundColor Red
exit 1
