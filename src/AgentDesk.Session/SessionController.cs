using System.Drawing.Imaging;
using AgentDesk.Core;
using AgentDesk.Session.Interop;
using AgentDesk.Session.Launcher;
using AgentDesk.Session.Viewer;

namespace AgentDesk.Session;

/// <summary>
/// 子会话生命周期控制器。状态迁移见 docs/architecture.md 第 3 节。
/// <para>必须在 UI 线程上创建；StartAsync 会切到后台线程做拉起，避免卡住消息循环。</summary>
public sealed class SessionController
{
    private readonly RdpHostWindow _window;
    private readonly SessionOptions _options;
    private readonly Action<string> _log;
    private readonly TaskLauncher _launcher;
    private string? _taskName;

    public SessionController(RdpHostWindow window, SessionOptions options, Action<string> log)
    {
        _window = window;
        _options = options;
        _log = log;
        _launcher = new TaskLauncher(log);
        _window.Log = log;
    }

    public SessionState State { get; private set; } = SessionState.Idle;

    public uint ChildSessionId { get; private set; }

    public bool InputBlocked { get; private set; }

    public string? LastError { get; private set; }

    public event Action<SessionState>? StateChanged;

    /// <summary>创建并启动子会话，全程约 3-8 秒。</summary>
    public async Task StartAsync()
    {
        if (!ChildSessionApi.IsElevated())
        {
            throw new InvalidOperationException("创建子会话需要管理员权限，Host 必须以提权身份运行。");
        }

        SessionConstraints.EnsureMatchesPrimary(_options.DesktopWidth, _options.DesktopHeight,
            Screen.PrimaryScreen?.Bounds.Width ?? 0, Screen.PrimaryScreen?.Bounds.Height ?? 0);

        Transition(SessionState.Enabling);
        if (!ChildSessionApi.Enable())
        {
            LastError = "WTSEnableChildSessions 失败（家庭版不支持子会话）。";
            Transition(SessionState.Failed);
            throw new InvalidOperationException(LastError);
        }

        if (!ChildSessionApi.IsEnabled(out var enabled) || !enabled)
        {
            LastError = "子会话能力未开启。";
            Transition(SessionState.Failed);
            throw new InvalidOperationException(LastError);
        }

        _log("子会话能力已开启");

        // 每个用户同时只能有一个子会话。现在会话由控制台自己的 RDP 控件创建（原生画面），
        // Host 不再抢这个连接：已有会话能复用就复用，只有它属于 BetterGI 时才拒绝。
        _log("开始检查既有子会话");
        if (ChildSessionApi.TryGetId(out var existing))
        {
            _log($"读到既有会话 id={existing}");
            var state = ChildSessionApi.GetStateName(existing);
            _log($"既有会话状态={state}");
            var processes = ChildSessionApi.GetProcessNames(existing);
            _log($"既有会话进程数={processes.Count}");
            _log($"检测到已有子会话 {existing}：状态 {state}，进程 {processes.Count} 个");

            // 系统会一直记着上一次的子会话 id，哪怕那个会话早就注销掉了。
            // 以前这里只看"有没有 id"，于是把空壳（状态 Unknown、0 个进程）当成活会话复用：
            // RDP 连一个不存在的会话，Windows 现场新建一个，登录界面于是又要人重新输账号，
            // 而 B 端把 Agent 拉进那个空壳 id 必然失败。现场记录：读到 3（Unknown/0 进程），
            // 实际登录进的是新开的 4。
            if (ChildSessionApi.IsGone(existing))
            {
                _log($"系统记录的子会话 {existing} 已不存在（状态 {state}），忽略，等控制台新建");
            }
            else if (ChildSessionApi.IsEmptyShell(existing))
            {
                // 断连后没注销干净的骨架会话：dwm 已经没了，RDP 连进去只会撞登录界面，
                // 而被 WTSGetChildSessionId 读到时又会被当成"已有会话"复用，Agent 永远进不去。
                _log($"系统记录的子会话 {existing} 是空壳（状态 {state}，进程 {processes.Count} 个，没有 dwm），注销它");
                ChildSessionApi.Logoff(existing);

                for (var wait = 0; wait < 50 && !ChildSessionApi.IsGone(existing); wait++)
                {
                    await Task.Delay(200).ConfigureAwait(true);
                }

                _log(ChildSessionApi.IsGone(existing)
                    ? $"空壳会话 {existing} 已清理"
                    : $"空壳会话 {existing} 清理超时，继续往下走");
            }
            else
            {
                var owner = ResidualSessionPolicy.Detect(processes);
                if (owner != ResidualOwner.Unknown)
                {
                    LastError = ResidualSessionPolicy.Describe(owner, existing);
                    Transition(SessionState.Failed);
                    throw new InvalidOperationException(LastError);
                }

                _log($"复用已有子会话 {existing}");
            }
        }

        // 画面和连接都归控制台，Host 只等"会话出现"再往里拉起 Agent。
        Transition(SessionState.Connecting);
        _log("等待控制台连接子会话（画面由控制台的原生 RDP 控件渲染）");

        var deadline = DateTime.Now + TimeSpan.FromSeconds(120);
        while (DateTime.Now < deadline)
        {
            if (ChildSessionApi.TryGetId(out var id) && id != 0 && !ChildSessionApi.IsGone(id))
            {
                ChildSessionId = id;
                break;
            }

            await Task.Delay(300).ConfigureAwait(true);
        }

        if (ChildSessionId == 0)
        {
            LastError = "等待子会话出现超时（控制台的画面窗口没有连上）。";
            Transition(SessionState.Failed);
            throw new InvalidOperationException(LastError);
        }

        _log($"子会话 id = {ChildSessionId}");
        ChildSessionMarker.Write(ChildSessionId);

        Transition(SessionState.Ready);
        await WaitForShellAsync().ConfigureAwait(true);

        if (!_options.KeepShell && ChildSessionApi.KillShell(ChildSessionId) > 0)
        {
            _log($"会话 {ChildSessionId} 已结束 explorer（不需要桌面外壳）");
        }

        await LaunchAsync().ConfigureAwait(true);

        // 输入屏蔽是控制台的事：RDP 控件的 Input Capture Window 由画面上那个进程自己关掉，
        // 提权端碰不到它（UIPI），也不该去碰。
        InputBlocked = true;
        _log("输入屏蔽随控制台的画面窗口生效（Agent 注入通道不受影响）");
    }

    /// <summary>
    /// 输入屏蔽现在由控制台的画面窗口自己完成（它才拿得到 RDP 控件的 Input Capture Window）。
    /// Host 这边只记录状态，保证旧的调用方不会以为它改动了什么。
    /// </summary>
    public bool SetInputBlocked(bool blocked)
    {
        if (ChildSessionId == 0)
        {
            return false;
        }

        InputBlocked = true;
        _log(blocked
            ? "输入屏蔽请求：RDP 输入窗口始终关闭，键鼠不会被吸进子会话"
            : "忽略放开输入请求：RDP 输入捕获会抢走本机键鼠，控制台必须自己转发输入");
        return true;
    }

    /// <summary>抓一张画面写到 <paramref name="directory"/>，返回文件路径。</summary>
    public string? Snapshot(string directory)
    {
        var bitmap = _window.Snapshot();
        if (bitmap is null)
        {
            return null;
        }

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"snapshot-{DateTime.Now:HHmmss}.png");
        bitmap.Save(path, ImageFormat.Png);
        bitmap.Dispose();
        return path;
    }

    /// <summary>
    /// 会话在 Host 不知情的情况下消失（被系统注销、RDP 连接断掉等）。
    /// 由外部健康检查调用，把状态机拉回 Failed，避免继续对外宣称 Running。
    /// </summary>
    public void MarkLost(string reason)
    {
        if (State is SessionState.Failed or SessionState.LoggedOff)
        {
            return;
        }

        _log($"子会话 {ChildSessionId} 已消失：{reason}");
        LastError = reason;
        ChildSessionId = 0;
        ChildSessionMarker.Clear();
        InputBlocked = false;
        Transition(SessionState.Failed);
    }

    /// <summary>注销会话并清理临时任务。</summary>
    public void Logoff()
    {
        if (ChildSessionId != 0)
        {
            var id = ChildSessionId;

            // 只"请求"注销，然后自己轮询：WTSLogoffSession(wait:true) 要等会话里所有进程退场，
            // 碰上不肯退的程序能卡几十秒，这段时间控制台一问状态就被拖着，画面永远在"正在连接"。
            ChildSessionApi.Logoff(id);

            var deadline = DateTime.Now + TimeSpan.FromSeconds(15);
            while (DateTime.Now < deadline && !ChildSessionApi.IsGone(id))
            {
                Thread.Sleep(200);
            }

            // 超时也照样往下走：会话已经不可用了，留着状态没意义——但日志里要说清没等干净。
            _log(ChildSessionApi.IsGone(id)
                ? $"已注销子会话 {id}"
                : $"已请求注销子会话 {id}，15 秒后仍未完全退出（继续按已注销处理）");
        }

        _launcher.Delete(_taskName ?? string.Empty);
        _taskName = null;
        ChildSessionId = 0;
        ChildSessionMarker.Clear();
        InputBlocked = false;
        Transition(SessionState.LoggedOff);
    }

    /// <summary>
    /// 系统报的子会话号变了（旧的被注销、控制台另建了一个）：把 Agent 挪进新会话。
    /// <para>
    /// 不挪的后果今天现场见过：Agent 留在会话 5 干活，人看到的却是会话 7 的画面，
    /// 抓屏全是 BitBlt 错误码 0，界面上还写着"Agent 运行中"。两边一旦分家，所有操作都是空的。
    /// </para>
    /// </summary>
    public async Task<bool> RetargetAsync(uint sessionId)
    {
        if (sessionId == 0 || string.IsNullOrEmpty(_options.TargetPath))
        {
            return false;
        }

        _log($"子会话改判：{ChildSessionId} → {sessionId}，把 Agent 挪过去");
        ChildSessionId = sessionId;
        ChildSessionMarker.Write(sessionId);
        InputBlocked = true;

        await LaunchAsync().ConfigureAwait(true);
        return State == SessionState.Running;
    }

    /// <summary>
    /// 会话还在、只是里面的 Agent 掉了（进程被关、崩溃等）：在这个已有会话里重新拉起 Agent。
    /// 重建整个会话代价太大（要重新登录），这里只补进程。
    /// </summary>
    public async Task<bool> RelaunchAgentAsync()
    {
        if (State != SessionState.Running || ChildSessionId == 0 || string.IsNullOrEmpty(_options.TargetPath))
        {
            return false;
        }

        var sessionId = ChildSessionId;
        var path = _options.TargetPath;

        try
        {
            var task = await Task.Run(() =>
                _launcher.LaunchInSession(sessionId, path, _options.TargetArguments, Path.GetDirectoryName(path)))
                .ConfigureAwait(true);
            _launcher.Delete(task);
        }
        catch (Exception ex)
        {
            _log("重新拉起 Agent 失败：" + ex.GetBaseException().Message);
            return false;
        }

        _log($"已在会话 {sessionId} 重新拉起 Agent");
        return true;
    }

    private async Task WaitForShellAsync()
    {
        var deadline = DateTime.Now + _options.ReadyTimeout;
        while (DateTime.Now < deadline)
        {
            if (ChildSessionApi.HasShell(ChildSessionId))
            {
                _log($"会话 {ChildSessionId} 已完成登录（出现 explorer）");
                return;
            }

            await Task.Delay(250).ConfigureAwait(true);
        }

        // 没有 shell 也不阻塞拉起：--no-shell 模式本来就没有外壳。
        _log($"会话 {ChildSessionId} 未检测到 explorer，继续拉起（可能已配置精简外壳）");
    }

    private async Task LaunchAsync()
    {
        if (string.IsNullOrEmpty(_options.TargetPath))
        {
            _log("没有配置目标程序，跳过拉起");
            return;
        }

        Transition(SessionState.Launching);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var sessionId = ChildSessionId;
            var path = _options.TargetPath;
            var arguments = _options.TargetArguments;
            var workingDirectory = Path.GetDirectoryName(path);

            try
            {
                _taskName = await Task.Run(() =>
                    _launcher.LaunchInSession(sessionId, path, arguments, workingDirectory))
                    .ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                LastError = "拉起失败：" + ex.GetBaseException().Message;
                _log(LastError);
                await Task.Delay(1500).ConfigureAwait(true);
                continue;
            }

            await Task.Delay(_options.LaunchVerifyDelay).ConfigureAwait(true);

            // RunEx 返回成功不代表进程起来了，必须回查。
            if (TaskLauncher.IsRunning(ChildSessionId, path))
            {
                _log($"回查确认：{Path.GetFileName(path)} 已在会话 {ChildSessionId} 运行");
                _launcher.Delete(_taskName);
                _taskName = null;
                Transition(SessionState.Running);
                return;
            }

            _log($"回查发现目标未启动（第 {attempt} 次），重试");
            _launcher.Delete(_taskName);
            _taskName = null;
        }

        LastError = "拉起后目标进程始终未出现。";
        Transition(SessionState.Failed);
        throw new InvalidOperationException(LastError);
    }

    private void Transition(SessionState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }
}
