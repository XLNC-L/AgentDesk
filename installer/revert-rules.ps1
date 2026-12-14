# AgentDesk 卸载时调用：把写进第三方 agent 规则文件里的受管段落撤掉。
# 只删两端标记之间的内容，编码 / BOM / 换行按原文件原样保留；标记只有一半就不动。
# 逻辑与程序端 RuleWriter.TryRevert 保持一致。
param(
    [Parameter(Mandatory = $true)][string]$List
)

$ErrorActionPreference = 'Continue'
$beginMark = '<!-- agentdesk:begin'
$endMark = '<!-- agentdesk:end -->'

function Tidy([string]$text, [string]$newline) {
    $lines = $text.Replace("`r`n", "`n").Split("`n")
    $kept = New-Object System.Collections.Generic.List[string]
    $blanks = 0
    foreach ($line in $lines) {
        if ($line.Trim().Length -eq 0) {
            $blanks++
            if ($blanks -gt 2) { continue }
        }
        else {
            $blanks = 0
        }
        $kept.Add($line)
    }
    while ($kept.Count -gt 0 -and $kept[$kept.Count - 1].Trim().Length -eq 0) {
        $kept.RemoveAt($kept.Count - 1)
    }
    if ($kept.Count -eq 0) { return '' }
    return ($kept -join $newline) + $newline
}

function RevertOne([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    try {
        $bytes = [System.IO.File]::ReadAllBytes($path)
        $hasBom8 = $false
        $isU16 = $false

        if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
            $hasBom8 = $true
            $text = (New-Object System.Text.UTF8Encoding($false)).GetString($bytes, 3, $bytes.Length - 3)
        }
        elseif ($bytes.Length -ge 2 -and $bytes[0] -eq 0xFF -and $bytes[1] -eq 0xFE) {
            $isU16 = $true
            $text = (New-Object System.Text.UnicodeEncoding($false, $true)).GetString($bytes, 2, $bytes.Length - 2)
        }
        else {
            $text = (New-Object System.Text.UTF8Encoding($false)).GetString($bytes)
        }

        $b = $text.IndexOf($beginMark, [System.StringComparison]::Ordinal)
        $e = $text.IndexOf($endMark, [System.StringComparison]::Ordinal)
        if ($b -lt 0 -and $e -lt 0) { return }
        if ($b -lt 0 -or $e -lt $b) { return }

        # 换行按第一个换行符判定，写回时不做整篇归一化：混着 CRLF 和 LF 的文件也照原样。
        $lfAt = $text.IndexOf("`n")
        if ($lfAt -gt 0 -and $text[$lfAt - 1] -eq "`r") { $newline = "`r`n" } else { $newline = "`n" }

        $out = Tidy ($text.Substring(0, $b) + $text.Substring($e + $endMark.Length)) $newline

        $tmp = $path + '.agentdesk-tmp'
        if ($isU16) {
            [System.IO.File]::WriteAllText($tmp, $out, (New-Object System.Text.UnicodeEncoding($false, $true)))
        }
        elseif ($hasBom8) {
            [System.IO.File]::WriteAllText($tmp, $out, (New-Object System.Text.UTF8Encoding($true)))
        }
        else {
            [System.IO.File]::WriteAllText($tmp, $out, (New-Object System.Text.UTF8Encoding($false)))
        }

        [System.IO.File]::Copy($tmp, $path, $true)
        Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    }
    catch {
        # 单个文件失败不影响其他文件，也别把卸载卡住。
    }
}

if (Test-Path -LiteralPath $List) {
    foreach ($line in [System.IO.File]::ReadAllLines($List)) {
        $t = $line.Trim()
        if ($t.Length -gt 0) { RevertOne $t }
    }
}