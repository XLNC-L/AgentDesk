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
    private readonly TrayAppRecovery _trayApps = new();

    public SessionController(RdpHostWindow window, SessionOptions options, Action<string> log)
    {
        _window = window;
        _options = options;
        _log = log;
        _launcher = new TaskLauncher(log);
        _window.Log = log;
    }

    private volatile SessionState _state = SessionState.Idle;
    public SessionState State => _state;

    public uint ChildSessionId { get; private set; }

    public bool InputBlocked { get; private set; }

    public string? LastError { get; private set; }

    public event Action<SessionState>? StateChanged;

    /// <summary>创建并启动子会话，全程约 3-8 秒。</summary>
    public async Task StartAsync(bool connectFromHost = false)
    {
        // IPC/HTTP 来自线程池。把状态检查和启动一起交给 STA，多个请求同时到达也只连一次。
        if (_window.InvokeRequired)
        {
            await (Task)_window.Invoke(new Func<Task>(() => StartAsync(connectFromHost)));
            return;
        }

        if (State is not (SessionState.Idle or SessionState.LoggedOff or SessionState.Failed))
        {
            return;
        }

        LastError = null;
        Transition(SessionState.Enabling);
        try
        {
            await ConnectAndLaunchAsync(connectFromHost);
        }
        catch (Exception ex) when (State != SessionState.Failed)
        {
            LastError = ex.GetBaseException().Message;
            Transition(SessionState.Failed);
            throw;
        }
    }

    private async Task ConnectAndLaunchAsync(bool connectFromHost)
    {
        if (!ChildSessionApi.IsElevated())
        {
            throw new InvalidOperationException("创建子会话需要管理员权限，Host 必须以提权身份运行。");
        }

        SessionConstraints.EnsureMatchesPrimary(_options.DesktopWidth, _options.DesktopHeight,
            Screen.PrimaryScreen?.Bounds.Width ?? 0, Screen.PrimaryScreen?.Bounds.Height ?? 0);

        EnvironmentProbe.EnsureSessionPolicy(_log);
        if (!ChildSessionApi.Enable())
        {
            throw new InvalidOperationException("WTSEnableChildSessions 失败（家庭版不支持子会话）。");
        }

        if (!ChildSessionApi.IsEnabled(out var enabled) || !enabled)
        {
            throw new InvalidOperationException("子会话能力未开启。");
        }

        _log("子会话能力已开启");

        // 每个用户只有一个子会话。已有活动连接时直接复用，避免踢掉控制台画面。
        var needConnection = connectFromHost;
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
                _log($"系统记录的子会话 {existing} 已不存在（状态 {state}），忽略，等待新会话");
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
                    throw new InvalidOperationException(ResidualSessionPolicy.Describe(owner, existing));
                }

                needConnection = connectFromHost && state == "Disconnected";
                _log($"复用已有子会话 {existing}");
            }
        }

        if (ChildSessionId == 0) _trayApps.RememberMainDesktop();
        Transition(SessionState.Connecting);
        if (needConnection && !_window.IsConnected)
        {
            _log("后台常驻：由 Host 连接子会话");
            var credential = _options.ReadCredential?.Invoke() ?? (Domain: "", UserName: "", Password: "");
            _window.ConnectToChildSession(
                _options.DesktopWidth, _options.DesktopHeight,
                credential.Domain, credential.UserName, credential.Password);
        }
        else if (!connectFromHost)
        {
            _log("等待控制台连接子会话（画面由控制台的原生 RDP 控件渲染）");
        }

        var deadline = DateTime.Now + (connectFromHost ? _options.BindTimeout : TimeSpan.FromSeconds(120));
        while (true)
        {
            if (ChildSessionApi.TryGetId(out var id) && !ChildSessionApi.IsGone(id)
                && (!needConnection || ChildSessionApi.GetStateName(id) != "Disconnected"))
            {
                ChildSessionId = id;
                break;
            }

            if (DateTime.Now >= deadline)
            {
                throw new InvalidOperationException(connectFromHost
                    ? "Host 连接子会话超时，请检查 RDP 连接和登录状态。"
                    : "等待子会话出现超时（控制台的画面窗口没有连上）。");
            }

            await Task.Delay(300).ConfigureAwait(true);
        }

        _log($"子会话 id = {ChildSessionId}");
        var resume = ChildSessionMarker.Read() == ChildSessionId;
        ChildSessionMarker.Write(ChildSessionId);
        _trayApps.Bind(ChildSessionId, resume, _log);

        // 隐藏窗口也要关掉输入捕获，避免连接后抢走本机键鼠。
        InputBlocked = !needConnection || _window.SetInputBlocked(true);
        Transition(SessionState.Ready);
        await WaitForShellAsync().ConfigureAwait(true);

        if (!_options.KeepShell && ChildSessionApi.KillShell(ChildSessionId) > 0)
        {
            _log($"会话 {ChildSessionId} 已结束 explorer（不需要桌面外壳）");
        }

        await LaunchAsync(waitForDesktop: connectFromHost).ConfigureAwait(true);
    }

    /// <summary>
    /// 把画面让给控制台：断开 Host 自己的 RDP 控件，让子会话变成 Disconnected。
    /// <para>
    /// 后台常驻时 Host 是会话的载体，一直连着；一个子会话同时只接受一个 RDP 客户端，
    /// 控制台这时候连同一个会话只会撞"内部错误"。这里断开的只是连接，会话不注销，
    /// Agent 继续在里头干活，抓屏本来就走 Agent 通道，不受影响。
    /// </para>
    /// 返回 true 表示现在没有 Host 连接占着画面（本来就没连，或者已经断开）。
    /// </summary>
    public bool YieldSurface(uint expectedId)
    {
        if (_window.InvokeRequired)
            return (bool)_window.Invoke(new Func<bool>(() => YieldSurface(expectedId)))!;
        if (State != SessionState.Running || ChildSessionId == 0 || expectedId != ChildSessionId)
            return false;

        if (!_window.IsConnected)
        {
            _log("画面本来就不在 Host 手上，无需让出");
            return true;
        }

        var ok = _window.Disconnect();

        // 断开是异步落地：这里**不能**循环等待。RDP 控件要靠 UI 线程的消息泵才能把断开做完，
        // 在 UI 线程上 Sleep 等着，等于把断开自己也卡住（现场：立刻返回变成拖了 20 秒才转 Disconnected）。
        // 所以只发出请求就回话，由控制台那边按需多等一会儿。
        _log(ok
            ? $"Host 画面已让出（子会话 {ChildSessionId} 正在转 Disconnected）"
            : "Host 断开控件失败");
        return ok;
    }

    /// <summary>
    /// 子会话在 Windows 侧的状态名（Active / Disconnected / None）。
    /// 让出画面之后控制台靠这个判断"现在能不能连了"。
    /// </summary>
    public string SessionStateName =>
        ChildSessionId == 0 ? "None" : ChildSessionApi.GetStateName(ChildSessionId);

    /// <summary>
    /// 隐藏窗口始终屏蔽输入。可见画面的输入由控制台自己处理。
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

    /// <summary>随 Host 的健康检查记录已在分身中启动的托盘应用。</summary>
    public void ObserveTrayApps()
    {
        if (ChildSessionId != 0)
        {
            _trayApps.ObserveChild(ChildSessionId);
        }
    }

    // 只登记已经存在、属于本应用的分身。待命时不连 RDP，也不补拉 Agent。
    public void RecoverSession()
    {
        if (ChildSessionId != 0 || !ChildSessionApi.TryGetId(out var id) || ChildSessionApi.ConfirmedGone(id)) return;
        using var main = System.Diagnostics.Process.GetCurrentProcess();
        var names = ChildSessionApi.GetProcessNames(id);
        if (!ResidualSessionPolicy.CanRecover(id, (uint)main.SessionId, ChildSessionMarker.Read(), names))
        {
            _log($"已有子会话 {id}，未确认归属，不自动接管");
            return;
        }

        ChildSessionId = id;
        _trayApps.RememberMainDesktop();
        _trayApps.Bind(id, true, _log);
        _log($"恢复分身记录 {id}，保持待命");
    }

    public void CheckPendingLogoff()
    {
        if (ChildSessionId == 0) return;
        if (ChildSessionApi.ConfirmedGone(ChildSessionId))
            CompleteLogoff();
        else
            ObserveTrayApps();
    }

    public bool Logoff(bool shuttingDown = false)
    {
        // 在同一 STA 上仲裁启动与注销。等待 WTS 回收期间不占用 IPC 状态查询线程。
        if (_window.InvokeRequired) return (bool)_window.Invoke(new Func<bool>(() => Logoff(shuttingDown)))!;
        if (!shuttingDown && State is (SessionState.Enabling or SessionState.Connecting or SessionState.WaitingForSession
            or SessionState.Ready or SessionState.Launching or SessionState.LoggingOff))
            return false;
        RecoverSession();
        var id = ChildSessionId;
        if (id == 0)
        {
            if (ChildSessionApi.TryGetId(out var other) && !ChildSessionApi.ConfirmedGone(other))
                return LogoffFailed($"子会话 {other} 归属未确认，已保留。");
            var marker = ChildSessionMarker.Read();
            if (marker != 0 && !ChildSessionApi.ConfirmedGone(marker))
                return LogoffFailed($"暂时无法确认子会话 {marker} 的状态，未执行注销。");
            CompleteLogoff();
            return true;
        }

        if (!ChildSessionApi.ConfirmedGone(id))
        {
            if (!ChildSessionApi.TryGetId(out var current) || current != id ||
                ResidualSessionPolicy.Detect(ChildSessionApi.GetProcessNames(id)) != ResidualOwner.Unknown)
                return LogoffFailed($"子会话 {id} 的归属发生变化，未执行注销。");

            Transition(SessionState.LoggingOff);
            _trayApps.ObserveChild(id);
            if (!ChildSessionApi.Logoff(id) && !ChildSessionApi.ConfirmedGone(id))
                return LogoffFailed($"Windows 未能注销分身 {id}，请稍后重试。");

            var deadline = Environment.TickCount64 + 15000;
            while (!ChildSessionApi.ConfirmedGone(id))
            {
                if (Environment.TickCount64 >= deadline)
                {
                    LastError = $"分身 {id} 仍在退出，已保留记录，稍后请用状态查询确认。";
                    _log(LastError);
                    return false; // 保持 LoggingOff，健康检查确认退出之前禁止按需重建。
                }
                Thread.Sleep(200);
            }
        }

        CompleteLogoff();
        return true;
    }

    private bool LogoffFailed(string error)
    {
        LastError = error;
        _log(error);
        Transition(SessionState.Failed);
        return false;
    }

    private void CompleteLogoff()
    {
        if (ChildSessionId != 0)
        {
            _log($"已确认子会话 {ChildSessionId} 退出");
            _trayApps.Restore(_log);
        }
        _launcher.Delete(_taskName ?? string.Empty);
        _taskName = null;
        ChildSessionId = 0;
        ChildSessionMarker.Clear();
        LastError = null;
        InputBlocked = false;
        // 只在 Windows 已确认注销后释放。让出画面或暂时断连时保留会话。
        _window.ReleaseViewer();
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
        _trayApps.Bind(sessionId, false, _log);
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

    private async Task LaunchAsync(bool waitForDesktop = false)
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

                // 后台首条命令会在 Running 时立即执行。此时 explorer 和 Agent 都可能
                // 已经起来，但登录画面还没退，抓屏会报 BitBlt 失败。
                if (waitForDesktop)
                {
                    var deadline = DateTime.UtcNow + _options.ReadyTimeout;
                    while (ChildSessionApi.HasProcess(sessionId, "LogonUI"))
                    {
                        if (DateTime.UtcNow >= deadline)
                        {
                            throw new InvalidOperationException($"子会话 {sessionId} 仍在登录界面，请检查登录状态。");
                        }

                        await Task.Delay(250).ConfigureAwait(true);
                    }
                }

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
        _state = state;
        StateChanged?.Invoke(state);
    }
}
