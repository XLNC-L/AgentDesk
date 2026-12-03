# AgentDesk 卸载脚本（给 zip 便携版用；setup.exe 装的请走控制面板）
# 做四件事：关进程、删 PATH 里的 bin、删快捷方式和自启、删安装目录
# 用法：双击 卸载.cmd（交互），或 卸载.ps1 -Yes -RemoveData（无人值守、连日志一起删）

param(
    [switch]$Yes,          # 所有确认默认「是」
    [switch]$RemoveData,   # 连日志、抓屏、会话记录一起删
    [switch]$KeepData      # 只删程序，保留日志（与 -RemoveData 互斥）
)

$ErrorActionPreference = 'Stop'

function Say($t) { Write-Host $t -ForegroundColor Cyan }
function Ok($t)  { Write-Host "  [完成] $t" -ForegroundColor Green }
function Warn($t){ Write-Host "  [注意] $t" -ForegroundColor Yellow }

function Ask($question, $default = 'N') {
    if ($Yes) { return $true }
    $hint = if ($default -eq 'Y') { '[Y/n]' } else { '[y/N]' }
    $a = Read-Host "  $question $hint"
    if ([string]::IsNullOrWhiteSpace($a)) { $a = $default }
    return ($a.Trim().ToLower() -in @('y', 'yes', '是', '要'))
}

Say ''
Say 'AgentDesk 卸载'
Say '---------------'

# --- 1. 找安装位置 -------------------------------------------------------------
$base = $null
$reg = 'HKCU:\Software\AgentDesk'
if (Test-Path $reg) { $base = (Get-ItemProperty $reg -Name InstallPath -ErrorAction SilentlyContinue).InstallPath }
if (-not $base -or -not (Test-Path (Join-Path $base 'app'))) {
    $guess = Join-Path $env:LOCALAPPDATA 'AgentDesk'
    if (Test-Path (Join-Path $guess 'app')) { $base = $guess }
}
if (-not $base) {
    $answer = Read-Host '  没找到安装记录，请输入安装目录（回车退出）'
    if ([string]::IsNullOrWhiteSpace($answer)) { Warn '已退出，什么都没动'; return }
    $base = $answer.Trim().Trim('"').TrimEnd('\')
}
if (-not (Test-Path (Join-Path $base 'app'))) {
    Warn "这个目录里没有 app 子目录，看着不像 AgentDesk：$base"
    if (-not (Ask '仍然继续？' 'N')) { return }
}

Say ''
Say "安装位置：$base"
if (-not (Ask '确认卸载这个位置？' 'N')) { Warn '已取消，什么都没动'; return }

# --- 2. 关掉正在跑的进程 -------------------------------------------------------
$names = 'AgentDesk', 'AgentDesk.Host', 'AgentDesk.Agent', 'agentdesk-mcp'
$running = Get-Process $names -ErrorAction SilentlyContinue
if ($running) {
    Warn "有 $($running.Count) 个 AgentDesk 进程在跑，先关掉它们。"
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    Ok '已关闭'
}

# --- 3. 删 bin 与 PATH ---------------------------------------------------------
$bin = Join-Path $base 'bin'
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if ($userPath -and $userPath -like "*$bin*") {
    $parts = $userPath -split ';' | Where-Object { $_ -and $_ -ne $bin }
    [Environment]::SetEnvironmentVariable('Path', ($parts -join ';'), 'User')
    Ok '已从用户 PATH 移除 bin'
}

# --- 4. 快捷方式与开机自启 -----------------------------------------------------
$ws = New-Object -ComObject WScript.Shell
foreach ($lnk in @(
        (Join-Path ([Environment]::GetFolderPath('Desktop')) 'AgentDesk.lnk'),
        (Join-Path (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs') 'AgentDesk.lnk'),
        'C:\Users\Public\Desktop\AgentDesk.lnk',
        (Join-Path (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs') 'AgentDesk.lnk')
    )) {
    if (Test-Path $lnk) { Remove-Item $lnk -Force -ErrorAction SilentlyContinue; Ok "删掉 $lnk" }
}
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if ((Get-ItemProperty $runKey -Name AgentDesk -ErrorAction SilentlyContinue).AgentDesk) {
    Remove-ItemProperty $runKey -Name AgentDesk -Force -ErrorAction SilentlyContinue
    Ok '已移除开机自启'
}

# --- 5. 删文件 -----------------------------------------------------------------
$keepLogs = if ($RemoveData) { $false } elseif ($KeepData) { $true } else { -not (Ask '连日志和设置一起删吗？（默认保留）' 'N') }
if ($keepLogs) {
    # 只删程序和 bin，logs 留下
    Remove-Item (Join-Path $base 'app') -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $bin) { Remove-Item $bin -Recurse -Force -ErrorAction SilentlyContinue }
    Ok "程序已删除，日志保留在 $(Join-Path $base 'logs')"
} else {
    Remove-Item $base -Recurse -Force -ErrorAction SilentlyContinue
    Ok "整个目录已删除：$base"
}

if (Test-Path $reg) { Remove-Item $reg -Recurse -Force -ErrorAction SilentlyContinue }

Say ''
Say '卸载完成。'
Write-Host '  这个 zip 包本身可以随便删了。' -ForegroundColor Gray
