# AgentDesk 安装脚本（由 安装.cmd 以管理员身份调起）
# 只做三件必须的事：拷文件、装命令行、问三个可选项。

$ErrorActionPreference = 'Stop'
$root    = Split-Path -Parent $PSScriptRoot          # 解压出来的包根目录
$srcApp  = Join-Path $root 'app'

function Say($t) { Write-Host $t -ForegroundColor Cyan }
function Ok($t)  { Write-Host "  [完成] $t" -ForegroundColor Green }
function Warn($t){ Write-Host "  [注意] $t" -ForegroundColor Yellow }

function Ask($question, $default = 'N') {
    $hint = if ($default -eq 'Y') { '[Y/n]' } else { '[y/N]' }
    $a = Read-Host "  $question $hint"
    if ([string]::IsNullOrWhiteSpace($a)) { $a = $default }
    return ($a.Trim().ToLower() -in @('y', 'yes', '是', '要'))
}

Say ''
Say 'AgentDesk 安装'
Say '---------------'

# --- 0. 系统检查 -------------------------------------------------------------
if (-not (Test-Path $srcApp)) {
    throw "包里缺 app 目录，请确认解压完整（当前：$root）"
}

$edition = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID
if ($edition -match 'Core|Home') {
    Warn "检测到 Windows 家庭版（$edition）。子会话不可用，程序能装但建不出分身。"
    if (-not (Ask '仍然继续安装？' 'N')) { return }
}

# --- 0.5 装到哪 ---------------------------------------------------------------
Say ''
Say '安装位置'
$defaultBase = Join-Path $env:LOCALAPPDATA 'AgentDesk'
$base = $null
for ($i = 0; $i -lt 3; $i++) {
    $answer = Read-Host "  安装到哪个目录？（回车用默认：$defaultBase）"
    if ([string]::IsNullOrWhiteSpace($answer)) { $answer = $defaultBase }
    $candidate = $answer.Trim().Trim('"').TrimEnd('\')

    # 必须是完整路径（形如 C:\xxx），否则像输入 esc 之外的杂字符会被当成相对目录
    if ($candidate -notmatch '^[A-Za-z]:\\') {
        Warn '请给完整路径，例如 C:\AgentDesk（只写 y / 目录名都不行）。'
        continue
    }
    if ($candidate -match '^[A-Za-z]:\\?$') {
        Warn '不能直接装在盘符根目录，请给一个子目录。'
        continue
    }
    $driveLetter = $candidate.Substring(0, 2)
    $driveInfo = Get-PSDrive -Name $candidate.Substring(0, 1) -ErrorAction SilentlyContinue
    if (-not $driveInfo) {
        Warn "这台机器上没有 $driveLetter 这个盘，请换一个。"
        continue
    }
    if ($candidate -like "$root*") {
        Warn '不能装进解压出来的包目录里，换个位置。'
        continue
    }
    try {
        New-Item -ItemType Directory -Force -Path $candidate | Out-Null
        $probe = Join-Path $candidate '.write-test'
        Set-Content -LiteralPath $probe -Value 'ok' -Encoding utf8
        Remove-Item -LiteralPath $probe -Force
    } catch {
        Warn "这个位置写不进去（可能是光驱、只读盘或没权限），请换一个能写的目录。"
        continue
    }
    if ($candidate -match '[^\x00-\x7F]') {
        Warn '路径里有中文/非 ASCII 字符：程序支持，但个别老旧工具可能不认，介意就换个纯英文路径。'
    }
    $base = $candidate
    break
}
if (-not $base) { throw '连续三次都没给到可用的目录，已退出。' }

$dstApp = Join-Path $base 'app'
$bin    = Join-Path $base 'bin'
Ok "安装到 $base"

# 记下装在哪，卸载脚本和以后的安装器都靠这条记录找回来
New-Item 'HKCU:\Software\AgentDesk' -Force | Out-Null
Set-ItemProperty 'HKCU:\Software\AgentDesk' -Name InstallPath -Value $base -Type String

if (Test-Path $dstApp) {
    Warn '这个位置已经装过一份 AgentDesk。'
    if (-not (Ask '覆盖升级（保留设置与日志）？' 'Y')) {
        Warn '已取消，什么都没改。'
        return
    }
}

# --- 1. 关掉正在跑的旧版本 ---------------------------------------------------
$running = Get-Process AgentDesk, AgentDesk.Host, AgentDesk.Agent, agentdesk-mcp -ErrorAction SilentlyContinue
if ($running) {
    Warn "有 $($running.Count) 个 AgentDesk 进程在跑，升级前要先关掉。"
    if (Ask '现在关掉它们继续安装？' 'Y') {
        $running | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
        Ok '已关闭'
    } else {
        Warn '已取消，什么都没改。'
        return
    }
}

# --- 2. 拷文件 ---------------------------------------------------------------
Say ''
Say '1/6 复制程序文件'
New-Item -ItemType Directory -Force -Path $dstApp, $bin | Out-Null
# /R:2 /W:2：万一有文件被别的进程占着，最多试两次就报错，绝不无限重试卡死
robocopy $srcApp $dstApp /MIR /R:2 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) {
    Warn "有文件复制不过去（robocopy 退出码 $LASTEXITCODE），可能是程序还在跑或被杀软占着。再试一次……"
    Get-Process AgentDesk, AgentDesk.Host, AgentDesk.Agent, agentdesk-mcp -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3
    robocopy $srcApp $dstApp /MIR /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "复制失败（robocopy 退出码 $LASTEXITCODE）。先彻底退出 AgentDesk（含托盘图标）再重装。" }
}
$console = Join-Path $dstApp 'AgentDesk.exe'
if (-not (Test-Path $console)) { throw "复制后找不到 $console" }
Ok "程序在 $dstApp"

# --- 3. 命令行 + PATH --------------------------------------------------------
Say ''
Say '2/6 装命令行（agentdesk-cli / agentdesk-mcp）'
foreach ($n in 'agentdesk-cli.exe', 'agentdesk-mcp.exe') {
    $p = @(
        (Join-Path $srcApp "cli\$n"),
        (Join-Path $srcApp $n)
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($p) {
        # 程序是自包含发布：exe 旁边必须整套运行时（hostfxr/coreclr 等），
        # 单独把 exe 复制到 bin 会报“必须安装 .NET”。所以 bin 里只放一个转发脚本。
        $stem = [IO.Path]::GetFileNameWithoutExtension($n)
        $shim = Join-Path $bin "$stem.cmd"
        $body = "@echo off`r`n`"%~dp0..\app\$stem.exe`" %*"
        Set-Content -LiteralPath $shim -Value $body -Encoding ASCII
        # 老版本在这留下过 exe/dll/deps/runtimeconfig，清掉免得混用
        Get-ChildItem $bin -Filter "$stem.*" -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -ne '.cmd' } | Remove-Item -Force -ErrorAction SilentlyContinue
        Ok "$stem.cmd → app\$stem.exe"
    } else {
        Warn "包里没找到 $n"
    }
}
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if ($userPath -notlike "*$bin*") {
    [Environment]::SetEnvironmentVariable('Path', "$userPath;$bin".Trim(';'), 'User')
    Ok '已加进用户 PATH（新开终端生效）'
} else {
    Ok 'PATH 里已经有了'
}

# --- 4. 快捷方式（询问）------------------------------------------------------
Say ''
Say '3/6 桌面 / 开始菜单快捷方式'
if (Ask '要建快捷方式吗？' 'Y') {
    $ws = New-Object -ComObject WScript.Shell
    $targets = @(
        [Environment]::GetFolderPath('Desktop'),
        (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs')
    )
    foreach ($dir in $targets) {
        $lnk = $ws.CreateShortcut((Join-Path $dir 'AgentDesk.lnk'))
        $lnk.TargetPath = $console
        $lnk.WorkingDirectory = $dstApp
        $lnk.Description = 'AgentDesk - 给 AI 一个单独的 Windows 桌面'
        $lnk.Save()
    }
    Ok '桌面 + 开始菜单都建好了'
} else {
    Ok '跳过，没建快捷方式'
}

# --- 5. AI 客户端注册（询问）--------------------------------------------------
Say ''
Say '4/6 接入 AI 客户端'
$mcp = Join-Path $dstApp 'agentdesk-mcp.exe'
$claude = (Get-Command claude -ErrorAction SilentlyContinue)
$codex  = (Get-Command codex  -ErrorAction SilentlyContinue)
if (-not $claude -and -not $codex) {
    Warn '这台机器上没找到 claude / codex 命令行，跳过。'
    Warn "以后可以手动注册：agentdesk-mcp.exe 的路径是 $mcp"
} elseif (Ask '要自动注册到检测到的 AI 客户端吗？' 'Y') {
    if ($claude) {
        & claude mcp add -s user agentdesk -- $mcp 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) { Ok '已注册到 Claude Code' } else { Warn 'Claude Code 注册失败，可手动执行 claude mcp add' }
    }
    if ($codex) {
        & codex mcp add agentdesk -- $mcp 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) { Ok '已注册到 Codex' } else { Warn 'Codex 注册失败，可手动执行 codex mcp add' }
    }
} else {
    Ok '跳过，没注册'
}

# --- 6. 开机自启（询问）------------------------------------------------------
Say ''
Say '5/6 开机自启'
if (Ask '要开机自动启动 AgentDesk 吗？' 'N') {
    Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'AgentDesk' -Value "`"$console`""
    Ok '已加入登录启动（只启动控制台，不会自己建会话）'
} else {
    Ok '跳过'
}

# --- 7. 收尾 -----------------------------------------------------------------
Say ''
Say '6/6 启动'
if (Ask '现在启动 AgentDesk 吗？' 'Y') {
    Start-Process -FilePath $console
    Ok '已启动，点窗口里的「启动并连接」'
} else {
    Ok "以后双击 $console 即可"
}

Say ''
Say '装完了。'
Write-Host "  程序：$dstApp" -ForegroundColor Gray
Write-Host "  命令：$bin" -ForegroundColor Gray
Write-Host '  给 AI 的接入说明：agentdesk-cli prompt' -ForegroundColor Gray
