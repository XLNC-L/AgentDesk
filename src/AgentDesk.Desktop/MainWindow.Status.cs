using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AgentDesk.Core.Contract;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using UiButton = Wpf.Ui.Controls.Button;

namespace AgentDesk.Desktop;

public partial class MainWindow
{
    // ---------------------------------------------------------------- 状态轮询

    private readonly StandbyMemory _standby = new();
    private long _nextWake;
    private async Task PollAsync()
    {
        _uiBeat++;

        if (_stoppingHost || _polling)
        {
            return;
        }

        _polling = true;
        try
        {
            // 没有管理员令牌也照常跑状态：界面显示「后台服务未运行 / 启动并连接」，
            // 权限说明等用户真去点启动那一刻再弹（见 OnOverlayActionClick）。
            // 提前把整块画面换成「缺少管理员权限」的卡，等于一打开就先吓人一跳。

            var status = await Task.Run(IpcClient.PollStatusAsync);
            if (_stoppingHost || _forceClose) return;
            var running = status != null;

            // 顺手把结果记下来：诊断框和卡片每次刷新都读这个缓存，
            // 别在 UI 线程上再探一遍端点（探不通时那一下就是一次肉眼可见的卡顿）。
            _hostOnline = running;
            if (!running)
            {
                if (_lastStatus?.BackgroundHost == true) InvalidateBackgroundSurface();
                _lastStatus = null;
                UpdateSessionPreview(null);
                if (_elevated && !_askingClose && !_forceClose && !_startingUp &&
                    Environment.TickCount64 >= _nextWake && HostWake.Requested)
                {
                    _nextWake = Environment.TickCount64 + 5000;
                    await StartHostAsync(standby: true);
                    return;
                }
                SetDot(GrayDot);
                SubtitleText.Text = "没有 Agent 在操作";
                StatusText.Text = "后台服务未运行";
                _tray?.SetStatus("空闲", "后台服务未运行");

                // 后台服务都不在了，接管/交还必然用不上：跟着一起灰。
                _agentAttached = false;
                SetTakeoverLabel(false);

                // 刚点过「启动并连接」：Host 起来要两三秒，这段时间别把卡片刷回去，
                // 否则转圈一闪就被「尚未启动」顶掉，看着像点了没反应。
                if (_startingUp && DateTime.UtcNow - _startedAt < TimeSpan.FromSeconds(12))
                {
                    _connectRequested = false;
                    return;
                }

                _startingUp = false;

                // 不自动拉起：初始状态就停在"尚未启动"这张卡上，等用户点「启动并连接」。
                // 和 BetterGI 的分身面板一致——建会话是有代价的动作，不该背着人做。
                if (!_paused)
                {
                    ShowOverlay("桌面分身尚未启动",
                        "点击「启动并连接」，AgentDesk 将创建独立桌面并建立 RDP 连接。",
                        "启动并连接", dot: RedDot);
                }

                _connectRequested = false;
                return;
            }

            var idle = status is { ChildSessionId: 0, State: "Idle" or "LoggedOff" }
                && (!IsVisible || !ShowInTaskbar) && _pip?.IsVisible != true && !_startingUp && !_askingClose;
            var release = _standby.ShouldRelease(idle, Environment.TickCount64);
            // 仍然每轮读取状态以响应唤起，隐藏期间不重复布局同一张待命卡片。
            if (!idle || _lastStatus?.State != status!.State || _lastSessionId != 0 ||
                status.StartRequestedAtUnixMs != _lastStatus.StartRequestedAtUnixMs ||
                status.BackgroundHost != _lastStatus.BackgroundHost)
                ApplyStatus(status!);
            if (release && _pip?.IsVisible != true)
            {
                if (_surface != null) InvalidateBackgroundSurface();
                if (IsVisible && !ShowInTaskbar) Hide();
                TrimMemory();
            }
            HealthTick();
        }
        catch (Exception ex)
        {
            StatusText.Text = "查询失败：" + ex.Message;
            App.Log("轮询失败：" + ex.Message);
        }
        finally
        {
            _polling = false;
        }
    }

    private void UpdateTakeoverAvailability(StatusDto status, bool paused)
    {
        // "有 agent 在操作"的判据：会话真在跑，而且至少有一个外部调用方动过手。
        // 控制台自己的轮询不算（Host 那边专门挡掉了 ConsoleClient）。
        // 已经被人占着座位时一律可用——否则"交还"会跟着一起灰掉，人就被锁在画面上了。
        var attached = paused
                       || (status.State == "Running" && !string.IsNullOrWhiteSpace(status.ClientName));

        if (_agentAttached && !attached)
        {
            _autoTakeoverSkippedLogged = false;
        }

        _agentAttached = attached;
    }

    /// <summary>有没有外部 agent 正在操作这个分身：接管/交还、自动接管都看它。</summary>
    private bool _agentAttached;

    /// <summary>「画面上有人动，但没 agent 可接管」这条日志只写一次，别按键刷屏。</summary>
    private bool _autoTakeoverSkippedLogged;

    private void ApplyStatus(StatusDto status)
    {
        if (status.BackgroundHost && (_lastSessionId != status.ChildSessionId ||
            (_lastState == "Running" && status.State != "Running")))
            InvalidateBackgroundSurface();
        _lastState = status.State;
        _lastSessionId = status.ChildSessionId;
        _lastStatus = status;
        _startingUp = false;
        UpdateSessionPreview(status);

        // Agent 卡死后 Host 正在自愈（或刚自愈完）。文案不在这里抢着写：
        // 先照常把画面和按钮状态刷完，最后再盖上去，免得恢复期间把别的刷新挡住。
        var recovery = status.AgentRecovery;

        var connectedSession = status.ChildSessionId > 0 ? $"分身会话 {status.ChildSessionId}" : "无子会话";

        // 顶部讲"谁在操作、在干什么"，底部讲连接本身——原来两行都在说"Agent 运行中"，纯重复。
        // 接管/交还这类"刚发生的事"要留住几秒（HoldSubtitle），别被下一秒的轮询冲成「空闲」。
        if (DateTime.UtcNow >= _subtitleHoldUntil)
        {
            SubtitleText.Text = DescribeAgentActivity(status);
            SubtitleText.ToolTip = BuildActivityTip(status, SubtitleText.Text);
            FitSubtitleToWindow();
        }
        StatusText.Text = $"后台服务在线 · {connectedSession} · {StateText(status.State)}";
        _tray?.SetStatus(SubtitleText.Text, $"{connectedSession} · {StateText(status.State)}");

        // 画中画得有会话才有画面。注销之后还让人点，就会顺手建一个新会话，
        // 看着像"注销没生效"；托盘菜单和顶栏那个按钮一起跟着走。
        var pipAvailable = PipAvailable(status);
        _tray?.SetPipEnabled(pipAvailable);
        PipButton.IsEnabled = pipAvailable;

        if (_watchMode != status.WatchMode && !_busyWithClick)
        {
            _watchMode = status.WatchMode;
            ApplyWatchUi();
        }

        // 人动手之后走开、到点被 Host 自动交回：这时候没人点任何按钮，界面容易看不出变化。
        // 只补一句「已自动交回」，不覆盖刚写完的交还摘要（那段时间 _subtitleHoldUntil 还没到）。
        if (_lastTakeoverPaused && !status.Paused && DateTime.UtcNow >= _subtitleHoldUntil)
        {
            HoldSubtitle("已自动交回给 agent：你停手够时长了",
                "这次你动了多久、开了关了哪些窗口、改了哪些控件，都已经写进交接记录，agent 下次动手前会看到。", 6);
        }

        _lastTakeoverPaused = status.Paused;

        // 「接管 / 交还」按钮跟着状态走：人正占着座位时点它就是交还。
        // 但刚点完 / 刚自动接管的那几秒，status 还是旧的，照它画会让图标翻回去再翻回来。
        var shownPaused = status.Paused;
        if (Environment.TickCount64 < _takeoverLocalUntilTicks && shownPaused != _takeoverLocalPaused)
        {
            shownPaused = _takeoverLocalPaused;
        }

        UpdateTakeoverAvailability(status, shownPaused);
        SetTakeoverLabel(shownPaused, App.Settings.ShowIcons && App.Settings.IconOnly);

        // 前台由控制台建会话。后台由 Host 建，等 Agent 就绪后再让可见窗口接画面。
        var live = status is { State: "Running", ChildSessionId: > 0 }
            || (!status.BackgroundHost && status.State is "Launching" or "Ready" or "WaitingForSession" or "Connecting");

        // 前台模式下，Host 把 agent 的 start 请求写进 status，由控制台建会话。
        // 这个判断必须放在 Failed 分支前面：会话一旦丢失，状态就停在 Failed，
        // 如果先 return，下面接管重建那段永远走不到，界面会死锁在「会话启动失败」，点「再试一次」也没反应。
        var pendingStart = status.StartRequestedAtUnixMs > 0
            && status.StartRequestedAtUnixMs != _autoStartStamp
            && !_paused
            && _elevated
            && !_startingUp;

        if (status.State == "Failed" && !pendingStart)
        {
            SetDot(RedDot);
            if (!_paused)
            {
                ShowOverlay("子会话没起来", status.LastError ?? "后台服务报告了失败，但没有给出原因。", "再试一次", dot: RedDot);
                ActionText.Text = "会话启动失败";
            }

            _connectRequested = false;
            return;
        }

        if (pendingStart)
        {
            _autoStartStamp = status.StartRequestedAtUnixMs;

            // 已经在起的路上：再接管一次只会把 RDP 控件按 0 ms 重建一遍，
            // 重建完连不上，画面在「正在连接画面…」卡好几分钟（实测连刷 20+ 条连接失败）。
            if (status.State is "Enabling" or "Connecting" or "WaitingForSession" or "Ready" or "Launching")
            {
                App.Log($"收到 agent 的 start 请求，但会话正在 {status.State}，这次不重复建");
                return;
            }

            // 刚建过一次就别再建：注销后重建要十几秒，这期间 status 还会回旧状态。
            if (_lastAutoStartAt != default && (DateTime.Now - _lastAutoStartAt).TotalSeconds < 5)
            {
                App.Log("收到 agent 的 start 请求，距上次建会话不到 5 秒，这次跳过");
                return;
            }

            _lastAutoStartAt = DateTime.Now;
            // Idle 时重启会丢失正在处理的 start 请求。
            var rebuild = status.State is "LoggedOff" or "Failed";
            _overlayRestartHost = rebuild;
            App.Log($"收到 agent 的 start 请求（{status.State}），控制台接管建会话");
            Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await StartSessionAsync(rebuild);
                }
                catch (Exception ex)
                {
                    App.Log("接管建会话失败：" + ex.Message);
                }
            });
            return;
        }
        // 用户自己点了注销：这不是"正在准备"，别再摆那句让人干等的文案。
        if (status.State == "LoggingOff")
        {
            _connectRequested = false;
            ActionText.Text = "正在注销分身…";
            ShowOverlay("正在注销分身…", "后台服务将继续待命。", null, dot: AmberDot, busy: true);
            return;
        }

        if (status.State == "LoggedOff")
        {
            _logoffAskedAt = default;
            SetDot(AmberDot);
            _connectRequested = false;
            _deskApplied = false;
            if (!_paused)
            {
                ActionText.Text = "会话已注销，画面已断开";
                ShowOverlay("桌面分身已注销",
                    "点击「重新开一个分身」开始新会话。",
                    "重新开一个分身", restartHost: true, dot: RedDot);
                ApplyLoggedOffDetail();
            }

            return;
        }

        // 后台常驻且会话还没建：这不是"正在准备"，是压根没开始，说清楚省得人干等。
        if (status.BackgroundHost && status.State == "Idle")
        {
            SetDot(AmberDot);
            if (!_paused)
            {
                ShowOverlay(status.ChildSessionId > 0 ? $"分身 {status.ChildSessionId} 仍在，等待重新连接" : "后台常驻中",
                    "AI 首次操作时会自动创建分身，也可以手动启动。",
                    "启动并连接", dot: AmberDot);
                ActionText.Text = "后台常驻 · 等 agent 来活儿";
            }

            return;
        }

        if (!live)
        {
            SetDot(AmberDot);
            if (!_paused)
            {
                ShowOverlay("正在准备子会话…", "后台服务正在建会话，建好后会自动连上画面，不用管它。", null, dot: AmberDot, busy: true);
                ActionText.Text = "正在准备子会话…";
            }

            return;
        }

        // 托盘只更新状态和画中画，不给隐藏的 RDP 画面反复创建动画和布局。
        if (status.BackgroundHost && (!IsVisible || !ShowInTaskbar)) return;
        SetDot(_surface?.IsConnected == true ? GreenDot : AmberDot);
        RestoreOverlayHint();

        if (_paused)
        {
            return;
        }

        // 注销已经发出去了：Host 那边可能还在收尾（会话里真有程序拦着会慢几秒）。
        // 这段时间绝不能再抢着连画面——连上去又被注销踢掉，界面只会来回闪"正在连接"。
        if (_logoffAskedAt != default)
        {
            var waited = (int)(DateTime.UtcNow - _logoffAskedAt).TotalSeconds;
            SetDot(AmberDot);
            if (!_paused)
            {
                ShowOverlay("正在注销分身…",
                    waited < 20
                        ? $"子会话里的程序正在退出（已经等了 {waited} 秒）。这一步不会动别的东西，等它自己走完。"
                        : $"已经等了 {waited} 秒还没收干净，可能有程序在弹「要保存吗」。切到分身里看一眼，或者等一下它会自己走完。",
                    null, dot: AmberDot, busy: true);
                ActionText.Text = "正在注销分身…";
            }

            return;
        }

        // 提权重启进来的：后台服务和会话可能都还在，但不替用户做主去接画面。
        // 例外是 agent 自己动手了（Host 这段时间收过命令），那就说明确实要用，直接接进来。
        if (_manualStart && !_userStarted)
        {
            if (status.LastCommandAtUnixMs >= _manualSince)
            {
                _userStarted = true;
            }
            else
            {
                SetDot(AmberDot);
                if (!_paused)
                {
                    ShowOverlay("桌面分身已就绪",
                        "后台服务和会话都在。点「启动并连接」把画面接过来，或者直接让 agent 动手。",
                        "启动并连接", dot: AmberDot);
                    ActionText.Text = "等你点启动";
                }

                return;
            }
        }

        EnsureSurfaceConnected(status);

        if (_surface?.IsConnected == true)
        {
            if (!_deskApplied)
            {
                _deskApplied = true;

                // 缩放属性连接前设会把连接踢掉，只能等连上之后再打开。
                if (App.Settings.AdaptiveScale)
                {
                    _surface.EnableAdaptive();
                    _surface.ForceRepaint();
                }

                UpdateSurfaceLayout();
                QueueSettle();
            }

            HideOverlay();
            ActionText.Text = _watchMode ? "观看模式：键鼠进不去子会话（AI 照常操作）" : "画面已连通，可以直接在画面里操作";
        }
        else
        {
            _deskApplied = false;
            ShowOverlay("正在连接画面…",
                "会话已经起来了，RDP 正在把画面接进窗口。\n"
                + "第一次在这台电脑上连，会弹出 Windows 凭据框：用户名已经填好，你只要输密码。\n"
                + "框里那句「登录没有成功」是上一次自动尝试的结果，不用管它。",
                null, dot: AmberDot, busy: true);
            ActionText.Text = "正在连接画面…";
        }

        UpdateBadge();

        if (!string.IsNullOrWhiteSpace(recovery))
        {
            // 恢复很快（半秒级），这里多半显示的是「刚恢复完成」那条，
            // 不然人只会看到程序莫名闪一下，不知道刚才自愈过。
            var done = recovery!.StartsWith("刚自动恢复");
            SetDot(done ? GreenDot : AmberDot);
            SubtitleText.Text = done ? "Agent 刚自动恢复完成" : "Agent 卡住了，正在自动恢复";
            StatusText.Text = recovery!;
            ActionText.Text = done ? "自愈完成，可以继续下令" : "正在重新拉起 Agent，几秒后自动恢复";
            _tray?.SetStatus(SubtitleText.Text, recovery!);
        }
    }

    private static string StateText(string state) => state switch
    {
        "Idle" => "空闲",
        "Enabling" => "正在开启子会话支持",
        "Connecting" => "正在连接",
        "WaitingForSession" => "等待系统注册会话",
        "Ready" => "会话已就绪",
        "Launching" => "正在启动 Agent",
        "Running" => "Agent 运行中",
        "LoggingOff" => "正在注销",
        "LoggedOff" => "已注销",
        "Failed" => "失败",
        _ => state,
    };

    /// <summary>把 IPC 命令翻成人话：这行字是给人看的，不是给日志看的。文案在 Core 里，命令行工具共用。</summary>
    private static string DescribeCommand(string command) => CommandText.Describe(command);

    /// <summary>
    /// 顶部那行"谁在干活"。有外部 agent 接入（它带了自己的 client 名）就报它的名字，
    /// 否则就是子会话里那个 AgentDesk.Agent 在执行控制台转发过去的动作。
    /// </summary>
    private static string DescribeAgentActivity(StatusDto status)
    {
        var who = string.IsNullOrWhiteSpace(status.ClientName) ? "AgentDesk Agent" : status.ClientName!;

        // "看得见结果"的动作优先；没有就退回最近一条命令（比如正在移动鼠标）。
        var command = status.LastAction ?? status.LastCommand;
        var at = status.LastAction is not null ? status.LastActionAtUnixMs : status.LastCommandAtUnixMs;
        if (string.IsNullOrEmpty(command) || at <= 0)
        {
            return $"{who} · 空闲";
        }

        // 抓帧是小窗和控制台自己为了看画面发起的，不是谁在操作，别读成「正在截屏」。
        if (command is "agentCapture" or "capture")
        {
            return $"{who} · 空闲";
        }

        var seconds = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - at) / 1000;
        var ago = seconds < 1 ? "刚刚"
            : seconds < 60 ? $"{seconds} 秒前"
            : $"{seconds / 60} 分钟前";

        // 最近这条命令被危险动作准入拒了：别再说「正在注销会话」，
        // 那会让人以为后台正忙、其实什么都没发生（顶栏卡在这儿一分钟就会有人来问）。
        if (!string.IsNullOrEmpty(status.LastRefusal) && status.LastRefusalAtUnixMs >= at)
        {
            var refusedSeconds = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - status.LastRefusalAtUnixMs) / 1000;
            var refusedAgo = refusedSeconds < 1 ? "刚刚"
                : refusedSeconds < 60 ? $"{refusedSeconds} 秒前"
                : $"{refusedSeconds / 60} 分钟前";
            return $"{who} · 被拒：{DescribeCommand(status.LastRefusal).Replace("正在", string.Empty)}"
                   + $"（{refusedAgo}）";
        }

        return $"{who} · {DescribeCommand(command)}（{ago}）";
    }

    /// <summary>
    /// 顶栏那句是缩写版：被拒的完整原因放悬停里。
    /// 原因动辄四十多字（"注销会把子会话立刻关掉：里面所有窗口、没保存的文件、agent 手上的上下文全没了。"），
    /// 直接铺在标题栏上会把右边五个按钮挤到窗口外面。
    /// </summary>
    private static object BuildActivityTip(StatusDto status, string shown)
    {
        var text = shown;
        if (!string.IsNullOrEmpty(status.LastRefusal)
            && status.LastRefusalAtUnixMs > 0
            && shown.Contains("被拒", StringComparison.Ordinal))
        {
            text += Environment.NewLine + (status.LastRefusalReason ?? "没有给出原因");
        }

        return new TextBlock
        {
            Text = text.Trim(),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 460,
        };
    }

    /// <summary>
    /// 按窗口宽度给顶栏文字留位置：右边按钮占的宽度是固定的，
    /// 剩下的才归中间那句，超了省略号、鼠标悬停看全文。
    /// </summary>
    private void FitSubtitleToWindow()
    {
        // 图标 + 标题 + 五个按钮 + 圆点 + 窗口按钮，实测约 800 px。
        const double chrome = 820;
        var room = ActualWidth - chrome;
        SubtitleText.MaxWidth = Math.Max(96, Math.Min(360, room));
    }

    // ---------------------------------------------------------------- 画面
    /// <summary>
    /// UI 线程看门狗：白屏那次进程活着、UIA 只剩 5 个按钮，最像"界面线程卡住不刷新"。
    /// <para>
    /// 早先的做法是往界面队列塞探针再等回音，实测不行：界面线程卡死时它往往正握着
    /// Dispatcher 的锁，探针连"投递"这一步都会堵住，看门狗跟着一起僵。
    /// 现在改成读心跳——轮询每转一圈把计数加一，这边只看这个数动不动，
    /// 全程不碰 Dispatcher，界面真死了它照样活着。
    /// </para>
    /// </summary>
    private void StartUiWatchdog()
    {
        var thread = new System.Threading.Thread(() =>
        {
            var lastBeat = -1;
            var lastChange = DateTime.UtcNow;
            var warned = false;

            while (!_watchdogStop)
            {
                System.Threading.Thread.Sleep(2000);

                var beat = _uiBeat;
                if (beat != lastBeat)
                {
                    lastBeat = beat;
                    lastChange = DateTime.UtcNow;
                    warned = false;
                    continue;
                }

                var idle = (DateTime.UtcNow - lastChange).TotalSeconds;
                if (idle >= 5 && !warned)
                {
                    warned = true;
                    App.Log($"[看门狗] 界面心跳停了 {idle:F0} 秒（{DateTime.Now:HH:mm:ss}）");
                }

                // 15 秒是个提醒线，60 秒就当真卡死处理：重开一个自己，相当于替用户做那次"杀进程重启"。
                if (idle >= 60)
                {
                    AutoRestart("界面卡死超过 60 秒");
                    return;
                }
            }
        })
        {
            IsBackground = true,
            Name = "AgentDesk.UiWatchdog"
        };
        thread.Start();
    }

    /// <summary>
    /// 界面线程真卡死了，进程自己是刷不回来的——重开一个自己，然后退出这次。
    /// 子会话、后台服务、Agent 都不受影响，新窗口起来会重新连上画面。
    /// 同一个进程只干一次：10 分钟内已经重开过就只记日志，避免来回重启。
    /// </summary>
    private static void AutoRestart(string reason)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                App.Log("[看门狗] 找不到自己的 exe，没法自动重开");
                return;
            }

            var marker = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentDesk", "last-auto-restart.txt");
            if (File.Exists(marker)
                && DateTime.Now - File.GetLastWriteTime(marker) < TimeSpan.FromMinutes(10))
            {
                App.Log("[看门狗] 10 分钟内已经自动重开过一次，这次只记日志、不再重开（避免反复重启）");
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                File.WriteAllText(marker, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {reason}");
            }
            catch
            {
                // 标记写不下去也照样重开：它只是防循环用的。
            }

            // --manual 是"等我点启动"的意思，自动重开时不该带上，否则回来了还要人再点一次。
            var args = Environment.GetCommandLineArgs().Skip(1)
                .Where(a => !string.Equals(a, "--manual", StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Contains(' ') ? "\"" + a + "\"" : a);

            // 先把单实例的地盘让出去，不然新进程敲得到门、以为自己多余就退了。
            SingleInstance.ReleaseForRestart(TimeSpan.FromSeconds(3));

            var info = new ProcessStartInfo(exe, string.Join(' ', args)) { UseShellExecute = false };
            Process.Start(info);
            App.Log($"[看门狗] {reason}，已重开一个自己（{exe} {string.Join(' ', args)}），这次退出");

            // 不用 Environment.Exit：界面线程真卡住时它会等着托管收尾，可能一直退不掉
            // （实测把 UI 线程挂起时，老进程能拖到线程恢复才真正消失）。直接杀自己最干脆。
            NativeMemory.TerminateProcess(NativeMemory.GetCurrentProcess(), 3);
        }
        catch (Exception ex)
        {
            App.Log("[看门狗] 自动重开失败：" + ex.Message);
        }
    }
}
