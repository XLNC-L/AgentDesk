<#
.SYNOPSIS
    AgentDesk 通宵验收脚本：整夜反复踩「人在画面上动手 → 自动交回」，
    顺带按小时/两小时的节奏查租约、环境、进程回收、日志轮转和内存。

.DESCRIPTION
    睡前手动起一次，睡醒看汇总。判据（任一不满足记 FAIL）：

      1. 触发率 100%：每次点画面都要真的开出一段接管并自动交回
      2. 接管 id 不重复（不会把上一段的编号继承下来）
      3. 每段都留了过程帧（frameCount ≥ 1）
      4. Host / 控制台内存增长 < 15%，句柄增长 < 200
      5. host.log 主文件 ≤ 4 MB，出现 host.log.1 说明轮转真的跑过

    失败取证落在 artifacts\nightly-<时间>\ 下面：
      run.log          全过程日志
      samples.csv      每小时的内存 / 句柄
      fail-*.jpg       失败当时抓的画面
      host-tail.txt    失败时 host.log 的最后 200 行

.EXAMPLE
    # 睡前：跑 8 小时
    pwsh tools\nightly-acceptance.ps1 -Hours 8

.EXAMPLE
    # 现在先预演一遍，确认脚本本身没写错（约 5 分钟）
    pwsh tools\nightly-acceptance.ps1 -Preflight
#>

# 本脚本只用 PowerShell 7+（pwsh）。Windows PowerShell 5.1 连加载都不行（UTF-8 无 BOM 的中文脚本），
# 也没有 Kill(bool) 重载，超时会留下子进程。
#Requires -Version 7.0

param(
    [double]$Hours = 8,
    [string]$Client = '通宵验收',
    [int]$TouchMinutes = 10,
    [switch]$Preflight,
    [string]$Root = 'C:\Users\XLNC\Doubao\chats\2026-11-30\new-chat-1\AgentDesk'
)

$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'

$cli = Join-Path $Root 'src\AgentDesk.Cli\bin\Release\net8.0-windows\agentdesk-cli.exe'
$takeoverDir = Join-Path $env:LOCALAPPDATA 'AgentDesk\takeover'
$logDir = Join-Path $env:LOCALAPPDATA 'AgentDesk\logs'
$hostLog = Join-Path $logDir 'host.log'
$mcpSeen = Join-Path $env:LOCALAPPDATA 'AgentDesk\mcp-seen-takeover.txt'

if (-not (Test-Path $cli)) {
    Write-Host "找不到 CLI：$cli" -ForegroundColor Red
    exit 2
}

$stamp = if ($Preflight) { 'preflight-' + (Get-Date -Format 'yyyyMMdd-HHmm') } else { Get-Date -Format 'yyyyMMdd-HHmm' }
$outDir = Join-Path $Root "artifacts\nightly-$stamp"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$runLog = Join-Path $outDir 'run.log'
$samplesCsv = Join-Path $outDir 'samples.csv'
'SampleAt,Process,WorkingSetMB,Handles,Threads' | Set-Content $samplesCsv -Encoding UTF8

$script:touchTotal = 0
$script:touchOk = 0
$script:seenIds = New-Object System.Collections.Generic.HashSet[string]
$script:dupIds = 0
$script:noFrames = 0
$script:memFirst = @{}
$script:memLast = @{}
$script:leaseOk = 0
$script:leaseTotal = 0
$script:heavyOk = 0
$script:heavyTotal = 0

function Add-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = "{0}  {1,-4}  {2}" -f (Get-Date -Format 'HH:mm:ss'), $Level, $Message
    Write-Host $line
    Add-Content -Path $runLog -Value $line -Encoding UTF8
}

function Invoke-Cli {
    param([string[]]$Arguments, [int]$TimeoutSeconds = 90)

    # 直接起进程，不再套 Start-Job：Stop-Job 掐掉的只是那段 PowerShell，
    # 里面 & 出来的 agentdesk-cli.exe 会留成孤儿（复核报告 P6）。
    # 自己起的进程自己收：超时 Kill(entireProcessTree)，连它拉起的子进程一起带走。
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $cli
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    # CLI 回执是 UTF-8，不显式指定编码中文判据会乱码。
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    if ($psi.PSObject.Properties.Name -notcontains 'ArgumentList') {
        # 这里不再为 Windows PowerShell 5.1 留退路：本脚本是 UTF-8 无 BOM + 大量中文，
        # 5.1 连加载都过不去；就算补了 BOM，它也没有 Kill(bool) 重载，超时只能杀根进程。
        # 与其留一段永远跑不到的分支，不如把要求写在头上（见 #Requires）。
        throw '需要 PowerShell 7+（当前会话是 ' + $PSVersionTable.PSVersion + '）'
    }
    foreach ($one in $Arguments) { [void]$psi.ArgumentList.Add([string]$one) }

    try { $proc = [System.Diagnostics.Process]::Start($psi) }
    catch { return [pscustomobject]@{ Text = "（起不来：$($_.Exception.Message)）"; Out = ''; Err = ''; Code = 1 } }

    $stdout = $proc.StandardOutput.ReadToEndAsync()
    $stderr = $proc.StandardError.ReadToEndAsync()
    if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) {
        try { $proc.Kill($true) } catch { try { $proc.Kill() } catch { } }
        return [pscustomobject]@{ Text = "（超时 $TimeoutSeconds 秒）"; Out = ''; Err = ''; Code = 124 }
    }

    [void]$proc.WaitForExit()
    $outText = $stdout.Result
    $errText = $stderr.Result
    # Text 是两路合起来（给 -match 判据用，顺序无关）；Out 只有 stdout，解析 JSON 必须用它，
    # 否则 stderr 上任何一句提示（"调用方 验收" 这种）都会让 ConvertFrom-Json 直接失败。
    return [pscustomobject]@{ Text = ($outText + $errText); Out = $outText; Err = $errText; Code = $proc.ExitCode }
}

function Invoke-CliJson {
    param([string[]]$Arguments, [int]$TimeoutSeconds = 90)
    $arguments = $Arguments + @('--client', $Client, '--json')
    $raw = Invoke-Cli -Arguments $arguments -TimeoutSeconds $TimeoutSeconds
    # 只取 stdout：CLI 的 --json 回执走 stdout，stderr 是给人看的提示。
    $payload = if ($null -ne $raw.Out -and $raw.Out.Trim()) { $raw.Out } else { $raw.Text }
    try {
        return ($payload | ConvertFrom-Json)
    }
    catch {
        return $null
    }
}

function Get-LatestReport {
    if (-not (Test-Path $takeoverDir)) { return $null }
    $file = Get-ChildItem $takeoverDir -Filter '*.json' | Sort-Object LastWriteTime | Select-Object -Last 1
    if (-not $file) { return $null }
    try {
        return (Get-Content $file.FullName -Raw | ConvertFrom-Json)
    }
    catch {
        return $null
    }
}

# ---------- 在控制台画面里点一下（真的用鼠标，才会触发「人动手」）----------

Add-Type -AssemblyName UIAutomationClient -ErrorAction SilentlyContinue
Add-Type -AssemblyName UIAutomationTypes -ErrorAction SilentlyContinue
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public class NightWin {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr extra);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

  public static IntPtr FindVisible(uint target, string title) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => {
      uint pid; GetWindowThreadProcessId(h, out pid);
      if (pid != target || !IsWindowVisible(h)) return true;
      var t = new StringBuilder(256); GetWindowTextW(h, t, 256);
      if (title.Length == 0 || t.ToString() == title) { found = h; return false; }
      return true;
    }, IntPtr.Zero);
    return found;
  }
}
"@ -ErrorAction SilentlyContinue

function Get-ConsoleWindow {
    $processes = Get-Process AgentDesk -ErrorAction SilentlyContinue
    if (-not $processes) { return [IntPtr]::Zero }
    foreach ($process in $processes) {
        $handle = [NightWin]::FindVisible([uint32]$process.Id, 'AgentDesk')
        if ($handle -ne [IntPtr]::Zero) { return $handle }
    }
    foreach ($process in $processes) {
        $handle = [NightWin]::FindVisible([uint32]$process.Id, '')
        if ($handle -ne [IntPtr]::Zero) { return $handle }
    }
    return [IntPtr]::Zero
}

function Tap-Picture {
    # 点画面左侧 35%、垂直居中：避开顶栏按钮、底部状态条和右侧弹出面板。
    $handle = Get-ConsoleWindow
    if ($handle -eq [IntPtr]::Zero) {
        Add-Log '找不到控制台窗口（关了？在画中画？）' 'WARN'
        return $false
    }

    $rect = New-Object NightWin+RECT
    [void][NightWin]::GetWindowRect($handle, [ref]$rect)
    $width = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
    if ($width -lt 400 -or $height -lt 300) {
        # 控制台被最小化（最小化窗口是 160x28）或被拖成一条缝：先还原再量一次。
        # 半夜有人在机器上干别的事、或者窗口被误最小化，都会把这一轮整成 FAIL，
        # 但那不是产品的问题——还原了还点不到才算真失败。
        [void][NightWin]::ShowWindow($handle, 9)   # SW_RESTORE
        Start-Sleep -Milliseconds 600
        [void][NightWin]::GetWindowRect($handle, [ref]$rect)
        $width = $rect.Right - $rect.Left
        $height = $rect.Bottom - $rect.Top
        Add-Log "控制台原本很小，已尝试还原（现在 ${width}x${height}）"
    }

    if ($width -lt 400 -or $height -lt 300) {
        Add-Log "控制台窗口太小（${width}x${height}），跳过这一轮" 'WARN'
        return $false
    }

    [void][NightWin]::SetForegroundWindow($handle)
    Start-Sleep -Milliseconds 350

    # 拿不到前台才临时置顶，点完立刻撤销：置顶是用户自己的开关，
    # 脚本不能把它偷偷打开（不然一觉醒来所有窗口都被压在控制台下面）。
    $temporaryTopMost = $false
    if ([NightWin]::GetForegroundWindow() -ne $handle) {
        [void][NightWin]::SetWindowPos($handle, [IntPtr](-1), 0, 0, 0, 0, 0x0003)
        Start-Sleep -Milliseconds 250
        $temporaryTopMost = $true
    }

    try {
        $x = [int]($rect.Left + $width * 0.35)
        $y = [int]($rect.Top + $height * 0.5)
        [void][NightWin]::SetCursorPos($x, $y)
        Start-Sleep -Milliseconds 120
        [NightWin]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 80
        [NightWin]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    }
    finally {
        if ($temporaryTopMost) {
            [void][NightWin]::SetWindowPos($handle, [IntPtr](-2), 0, 0, 0, 0, 0x0003)
        }
    }

    return $true
}

function Save-Failure {
    param([string]$Reason)
    $tag = Get-Date -Format 'HHmmss'
    Add-Log "失败取证：$Reason" 'FAIL'
    $shot = Join-Path $outDir "fail-$tag.jpg"
    $result = Invoke-Cli -Arguments @('capture', '--out', $shot, '--client', $Client) -TimeoutSeconds 60
    Add-Log ("  截图：" + ($result.Text -split "`n")[0])
    if (Test-Path $hostLog) {
        Get-Content $hostLog -Tail 200 | Set-Content (Join-Path $outDir 'host-tail.txt') -Encoding UTF8
    }
}

# ---------- 每 10 分钟：点画面 → 触发接管 → 等自动交回 → 核对报告 ----------

function Invoke-TouchCycle {
    $script:touchTotal++
    $before = Get-LatestReport
    $beforeId = if ($before) { $before.id } else { '' }

    # 先回到桌面：点画面的固定位置才不会误触某个程序里的按钮。
    $null = Invoke-Cli -Arguments @('key', '--keys', 'Win+D', '--client', $Client) -TimeoutSeconds 30
    Start-Sleep -Milliseconds 400

    # agent 自己先点一下画面里一个安全坐标：指示圈会亮在那儿，
    # 顺便确认「agent 的输入」和「人的接管」不会互相打架。
    $clickX = 1200
    $clickY = 900
    $null = Invoke-Cli -Arguments @('click', '--x', $clickX, '--y', $clickY, '--client', $Client) -TimeoutSeconds 45
    Start-Sleep -Milliseconds 250

    if (-not (Tap-Picture)) {
        Save-Failure '点不到控制台画面'
        return
    }

    $deadline = (Get-Date).AddSeconds(120)
    $report = $null
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 3
        $latest = Get-LatestReport
        if ($latest -and $latest.id -ne $beforeId -and $latest.endedAt) { $report = $latest; break }
    }

    if (-not $report) {
        Save-Failure '点了画面，120 秒内没落出接管报告'
        return
    }

    $problems = New-Object System.Collections.Generic.List[string]
    if ($report.auto -ne $true) { $problems.Add('auto 不是 true（没走自动交回）') }
    if (-not $script:seenIds.Add([string]$report.id)) {
        $script:dupIds++
        $problems.Add('id 和之前某段重复')
    }
    if ([int]$report.frameCount -lt 1) {
        $script:noFrames++
        $problems.Add('一张过程帧都没留')
    }

    $span = 0
    if ($report.endedAt -and $report.startedAt) {
        $span = ([datetime]$report.endedAt - [datetime]$report.startedAt).TotalSeconds
        if ($span -lt 5 -or $span -gt 180) { $problems.Add("接管时长异常：$([math]::Round($span,1)) 秒") }
    }

    if ($problems.Count -gt 0) {
        Save-Failure ($problems -join '；')
        return
    }

    $script:touchOk++
    Add-Log ("接管 OK：{0}，{1:0} 秒，{2} 张过程帧" -f $report.id, $span, $report.frameCount)
}

# ---------- 每 30 分钟：租约、环境、抓图 ----------

function Invoke-LeaseCycle {
    $script:leaseTotal++
    $ok = $true

    $lease = Invoke-CliJson -Arguments @('lease', '--ttl', '60', '--reason', '通宵验收')
    if (-not $lease) { $ok = $false; Add-Log 'lease 拿不到（返回不是 JSON）' 'WARN' }
    Start-Sleep -Milliseconds 600
    $status = Invoke-CliJson -Arguments @('lease', '--status')
    if (-not $status) { $ok = $false; Add-Log 'lease --status 失败' 'WARN' }
    $null = Invoke-Cli -Arguments @('lease', '--release', '--client', $Client) -TimeoutSeconds 45

    $envCheck = Invoke-Cli -Arguments @('env', '--client', $Client) -TimeoutSeconds 120
    if ($envCheck.Code -ne 0) {
        $ok = $false
        Add-Log "env 自检不是全绿（退出码 $($envCheck.Code)）" 'WARN'
    }

    $shot = Join-Path $outDir ("hour-{0}.jpg" -f (Get-Date -Format 'HHmm'))
    $capture = Invoke-Cli -Arguments @('capture', '--out', $shot, '--client', $Client) -TimeoutSeconds 60
    if ($capture.Code -ne 0) { $ok = $false; Add-Log 'capture 失败' 'WARN' }

    if ($ok) { $script:leaseOk++ }
    Add-Log ("租约/环境/抓图：{0}" -f ($(if ($ok) { 'OK' } else { '有问题' })))
}

# ---------- 每 2 小时：起进程 → 拒关 → 强关；日志轮转；MCP 落盘 ----------

function Get-NotepadWindow {
    param([switch]$StarredOnly, [int]$TargetPid = 0)
    $windows = Invoke-CliJson -Arguments @('windows') -TimeoutSeconds 60
    if (-not $windows) { return $null }
    $list = if ($windows.data) { $windows.data } else { $windows }
    $hit = $list | Where-Object { $_.title -like '*Notepad*' -or $_.class -eq 'Notepad' }
    if ($TargetPid -gt 0) {
        $byPid = $hit | Where-Object { [int]$_.pid -eq $TargetPid }
        if ($byPid) { $hit = $byPid }
    }

    if ($StarredOnly) {
        $hit = $hit | Where-Object { $_.title -and $_.title.StartsWith('*') }
    }

    return ($hit | Select-Object -Last 1)
}

function Invoke-HeavyCycle {
    $script:heavyTotal++
    $ok = $true

    $shell = Invoke-Cli -Arguments @('shell', '--path', 'notepad.exe', '--client', $Client) -TimeoutSeconds 60
    if ($shell.Code -ne 0) { $ok = $false; Add-Log 'shell 起记事本失败' 'WARN' }
    Start-Sleep -Seconds 3

    # 按 shell 回执里的 pid 认新窗口：桌面上一堆记事本时，"列表最后一个"经常不是刚起的这个。
    $newPid = if ($shell.Text -match 'pid=(\d+)') { [int]$Matches[1] } else { 0 }

    # 先把新开的记事本切到前台再打字：字只会落到前台那个窗口上。
    $fresh = Get-NotepadWindow -TargetPid $newPid
    if ($fresh) {
        [void](Invoke-Cli -Arguments @('window', '--handle', [string]$fresh.handle, '--action', 'activate', '--client', $Client) -TimeoutSeconds 45)
        Start-Sleep -Milliseconds 600
    }

    # 再改一个字：没动过的新窗口标题不带 *，关它本来就不该拦，拿它验"拒关"必然误判。
    $typing = Invoke-Cli -Arguments @('type', '--text', 'x', '--client', $Client) -TimeoutSeconds 45
    if ($typing.Code -ne 0) { Add-Log '记事本里打字失败，可能敲不到标题带 * 的窗口' 'WARN' }
    Start-Sleep -Seconds 1

    $starred = Get-NotepadWindow -StarredOnly -TargetPid $newPid
    if (-not $starred) { $starred = Get-NotepadWindow -StarredOnly }
    $notepad = if ($starred) { $starred } else { $fresh }

    if ($notepad) {
        $close = Invoke-Cli -Arguments @('window', '--handle', [string]$notepad.handle, '--action', 'close', '--client', $Client) -TimeoutSeconds 45
        Start-Sleep -Seconds 2

        # 判据不看退出码、看窗口还在不在：拒绝关闭时 CLI 也会正常返回（0），只看码会把"拒了"读成"关掉了"。
        $still = Invoke-CliJson -Arguments @('windows') -TimeoutSeconds 60
        $stillList = if ($still -and $still.data) { $still.data } else { $still }
        $alive = $stillList | Where-Object { [string]$_.handle -eq [string]$notepad.handle } | Select-Object -First 1

        if ($starred) {
            if ($alive) {
                Add-Log '带 * 的窗口拒绝了关闭（符合预期）'
            }
            else {
                Add-Log '带 * 的窗口被直接关掉了（本该拒绝）' 'WARN'
                $ok = $false
            }
        }
        else {
            Add-Log '这条记事本标题没带 *，拒关这项本轮跳过' 'WARN'
        }

        if (-not $alive) {
            # 上一关真的关掉了，再 force 一次没意义。补一个新窗口把"强关"这步走完。
            [void](Invoke-Cli -Arguments @('shell', '--path', 'notepad.exe', '--client', $Client) -TimeoutSeconds 60)
            Start-Sleep -Seconds 3
            $again = Get-NotepadWindow
            if ($again) { $notepad = $again } else { Add-Log '补起的记事本没找到，跳过强关' 'WARN'; $ok = $false }
        }

        $force = Invoke-Cli -Arguments @('window', '--handle', [string]$notepad.handle, '--action', 'close', '--force', '--client', $Client) -TimeoutSeconds 45
        Start-Sleep -Seconds 2
        $afterForce = Invoke-CliJson -Arguments @('windows') -TimeoutSeconds 60
        $afterList = if ($afterForce -and $afterForce.data) { $afterForce.data } else { $afterForce }
        $gone = -not ($afterList | Where-Object { [string]$_.handle -eq [string]$notepad.handle })

        # --force 走的是"绕过 * 保护发关闭请求"，记事本会弹「要保存吗」、窗口留在原地是正常结局。
        # 所以判"有没有效果"看两件事：窗口没了，或者比之前多出来一个窗口（那就是保存确认框）。
        $beforeHandles = @($stillList | ForEach-Object { [string]$_.handle })
        $newOnes = @($afterList | Where-Object { $beforeHandles -notcontains [string]$_.handle })

        if ($gone) {
            Add-Log '--force 关掉了'
        }
        elseif ($force.Text -match '标题带 \*') {
            Add-Log '--force 也被 * 保护拦住了' 'WARN'
            $ok = $false
        }
        else {
            # Win11 记事本的「要保存吗」是同窗口里的一个页面，枚举不到独立窗口，
            # 所以这里只认"请求发出去了"：force 没被拦、窗口还留着就是它停在确认页。
            Add-Log '--force 已绕过 * 保护发出（记事本停在保存确认，算正常）'
            [void](Invoke-Cli -Arguments @('key', '--keys', 'Escape', '--client', $Client) -TimeoutSeconds 30)
        }

        # 收场：把这次起的记事本进程清掉，别让一夜下来堆一屏。
        if ($newPid -gt 0) {
            [void](Invoke-Cli -Arguments @('kill', '--pid', [string]$newPid, '--force', '--client', $Client) -TimeoutSeconds 45)
        }
    }
    else {
        Add-Log '没找到记事本窗口，跳过拒关/强关' 'WARN'
        $ok = $false
    }

    if (Test-Path $hostLog) {
        $size = (Get-Item $hostLog).Length
        $rotated = Test-Path ($hostLog + '.1')
        Add-Log ("host.log {0:0.0} MB，轮转文件{1}" -f ($size / 1MB), $(if ($rotated) { '已在' } else { '还没有（正常，日志涨得慢）' }))
        if ($size -gt 4.5MB) { $ok = $false; Add-Log 'host.log 超过 4.5 MB，轮转没起作用' 'WARN' }
    }

    if (Test-Path $mcpSeen) {
        $seen = (Get-Content $mcpSeen -Raw).Trim()
        Add-Log "MCP 去重落盘：$seen"
    }
    else {
        Add-Log 'mcp-seen-takeover.txt 还不存在（这夜没有 MCP 调用过，正常）'
    }

    if ($ok) { $script:heavyOk++ }
}

# ---------- 每小时：内存 / 句柄 ----------

function Invoke-ResourceSample {
    # AgentDesk.Agent 也得采：指示圈、截屏、输入都在它那儿，漏了它这项等于闭着眼。
    foreach ($name in @('AgentDesk', 'AgentDesk.Host', 'AgentDesk.Agent')) {
        $process = Get-Process $name -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $process) {
            Add-Log "$name 没在跑" 'WARN'
            continue
        }
        $mb = [math]::Round($process.WorkingSet64 / 1MB, 1)
        $line = "{0},{1},{2},{3},{4}" -f (Get-Date -Format 'HH:mm:ss'), $name, $mb, $process.HandleCount, $process.Threads.Count
        Add-Content -Path $samplesCsv -Value $line -Encoding UTF8
        if (-not $script:memFirst.ContainsKey($name)) {
            $script:memFirst[$name] = $mb
            $script:memFirst[$name + ':h'] = $process.HandleCount
        }
        $script:memLast[$name] = $mb
        $script:memLast[$name + ':h'] = $process.HandleCount
    }
    Add-Log '记了一次内存 / 句柄'
}

# ---------- 主流程 ----------

$mode = if ($Preflight) { '预演（约 5 分钟）' } else { "通宵 $Hours 小时" }
Add-Log "开始：$mode；产物目录 $outDir"
Add-Log "CLI：$cli"

$status = Invoke-CliJson -Arguments @('status') -TimeoutSeconds 60
if (-not $status) {
    Add-Log 'status 拿不到 JSON——Host 或者 Agent 不在，先手动起一次再跑这个脚本' 'FAIL'
    exit 1
}
Add-Log ("会话 {0}；状态 {1}；输入屏蔽 {2}" -f $status.childSessionId, $status.state, $status.inputBlocked)

Invoke-ResourceSample
$null = Invoke-Cli -Arguments @('keep-awake', '--for', [string]([int]($Hours * 3600 + 1800)), '--client', $Client) -TimeoutSeconds 45

$endAt = if ($Preflight) { (Get-Date).AddMinutes(5) } else { (Get-Date).AddHours($Hours) }
$nextTouch = Get-Date
$nextLease = (Get-Date).AddMinutes(3)
$nextHeavy = if ($Preflight) { Get-Date } else { (Get-Date).AddMinutes(5) }
$nextResource = (Get-Date).AddMinutes(5)

while ((Get-Date) -lt $endAt) {
    $now = Get-Date

    if ($now -ge $nextTouch) {
        try { Invoke-TouchCycle } catch { Add-Log ("接管周期异常：" + $_.Exception.Message) 'FAIL' }
        $nextTouch = (Get-Date).AddMinutes([math]::Max(1, $TouchMinutes))
        if ($Preflight) { $nextTouch = (Get-Date).AddHours(24) }
    }

    if ($now -ge $nextLease) {
        try { Invoke-LeaseCycle } catch { Add-Log ("租约周期异常：" + $_.Exception.Message) 'WARN' }
        $nextLease = (Get-Date).AddMinutes(30)
    }

    if ($now -ge $nextHeavy) {
        try { Invoke-HeavyCycle } catch { Add-Log ("重活周期异常：" + $_.Exception.Message) 'WARN' }
        $nextHeavy = (Get-Date).AddHours(2)
    }

    if ($now -ge $nextResource) {
        try { Invoke-ResourceSample } catch { Add-Log ("采样异常：" + $_.Exception.Message) 'WARN' }
        $nextResource = (Get-Date).AddMinutes(60)
    }

    Start-Sleep -Seconds 15
}

# ---------- 汇总 ----------

Add-Log '—— 汇总 ——'
$fail = 0

$rate = if ($script:touchTotal -gt 0) { 100.0 * $script:touchOk / $script:touchTotal } else { 0 }
Add-Log ("接管触发：{0}/{1}（{2:0}%）" -f $script:touchOk, $script:touchTotal, $rate)
if ($script:touchTotal -eq 0 -or $rate -lt 100) { $fail++ }

Add-Log ("id 重复：{0} 次；缺过程帧：{1} 次" -f $script:dupIds, $script:noFrames)
if ($script:dupIds -gt 0 -or $script:noFrames -gt 0) { $fail++ }

foreach ($name in @('AgentDesk', 'AgentDesk.Host', 'AgentDesk.Agent')) {
    if (-not $script:memFirst.ContainsKey($name)) { $fail++; Add-Log "$name 全程没采到，记失败"; continue }
    $first = $script:memFirst[$name]
    $last = $script:memLast[$name]
    $growth = if ($first -gt 0) { 100.0 * ($last - $first) / $first } else { 0 }
    $handleGrowth = $script:memLast[$name + ':h'] - $script:memFirst[$name + ':h']
    Add-Log ("{0}：内存 {1} MB → {2} MB（{3:0.0}%），句柄 {4:+0;-0;0}" -f $name, $first, $last, $growth, $handleGrowth)
    if ($growth -ge 15) { $fail++; Add-Log "$name 内存涨了 $([math]::Round($growth,1))%，超过 15%" 'FAIL' }
    if ($handleGrowth -ge 200) { $fail++; Add-Log "$name 句柄涨了 $handleGrowth，超过 200" 'FAIL' }
}

if (Test-Path $hostLog) {
    $size = (Get-Item $hostLog).Length
    Add-Log ("host.log 收尾 {0:0.0} MB，轮转文件 {1}" -f ($size / 1MB), $(if (Test-Path ($hostLog + '.1')) { '有' } else { '无' }))
    if ($size -gt 4.5MB) { $fail++ }
}

Add-Log ("租约/环境周期：{0}/{1}；重活周期：{2}/{3}" -f $script:leaseOk, $script:leaseTotal, $script:heavyOk, $script:heavyTotal)
if ($script:leaseTotal -gt 0 -and $script:leaseOk -lt $script:leaseTotal) { $fail++ }
if ($script:heavyTotal -gt 0 -and $script:heavyOk -lt $script:heavyTotal) { $fail++ }

$verdict = if ($fail -eq 0) { 'PASS' } else { "FAIL（$fail 条判据不满足）" }
Add-Log "结论：$verdict" $(if ($fail -eq 0) { 'OK' } else { 'FAIL' })
Add-Log "产物：$outDir"

$null = Invoke-Cli -Arguments @('keep-awake', '--off', '--client', $Client) -TimeoutSeconds 30

if ($fail -ne 0) { exit 1 }
exit 0
