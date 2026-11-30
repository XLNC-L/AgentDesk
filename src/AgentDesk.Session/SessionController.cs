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

        // 每个用户同时只能有一个子会话，残留会话必须先处理，否则 Connect 会失败。
        // 但残留不等于"我们的"：也可能是 BetterGI 的桌面分身，不能直接注销掉。
        if (ChildSessionApi.TryGetId(out var existing))
        {
            var state = ChildSessionApi.GetStateName(existing);
            var processes = ChildSessionApi.GetProcessNames(existing);
            _log($"检测到残留子会话 {existing}：状态 {state}，进程 {processes.Count} 个" +
                 (processes.Count == 0 ? string.Empty : "（" + string.Join(",", processes.Take(8)) + "）"));

            var owner = ResidualSessionPolicy.Detect(processes);
            if (owner != ResidualOwner.Unknown)
            {
                LastError = ResidualSessionPolicy.Describe(owner, existing);
                Transition(SessionState.Failed);
                throw new InvalidOperationException(LastError);
            }

            _log($"注销残留子会话 {existing}（{ResidualSessionPolicy.Describe(owner, existing)}）");
            ChildSessionApi.Logoff(existing);
            var waitUntil = DateTime.Now + TimeSpan.FromSeconds(6);
            while (DateTime.Now < waitUntil && ChildSessionApi.TryGetId(out _))
            {
                await Task.Delay(200).ConfigureAwait(true);
            }
        }

        Transition(SessionState.Connecting);
        _window.ConnectToChildSession(_options.DesktopWidth, _options.DesktopHeight);

        Transition(SessionState.WaitingForSession);
        var deadline = DateTime.Now + _options.BindTimeout;
        while (DateTime.Now < deadline)
        {
            // 连上后立刻查会失败：系统还在注册会话，必须轮询。
            if (_window.IsConnected && ChildSessionApi.TryGetId(out var id))
            {
                ChildSessionId = id;
                break;
            }

            await Task.Delay(250).ConfigureAwait(true);
        }

        if (ChildSessionId == 0)
        {
            LastError = $"等待子会话注册超时（{_options.BindTimeout.TotalSeconds:0} 秒）。";
            Transition(SessionState.Failed);
            throw new InvalidOperationException(LastError);
        }

        _log($"子会话 id = {ChildSessionId}");

        Transition(SessionState.Ready);
        await WaitForShellAsync().ConfigureAwait(true);

        if (!_options.KeepShell && ChildSessionApi.KillShell(ChildSessionId) > 0)
        {
            _log($"会话 {ChildSessionId} 已结束 explorer（不需要桌面外壳）");
        }

        await LaunchAsync().ConfigureAwait(true);
        _window.SetInputBlocked(false);
        InputBlocked = false;
    }

    /// <summary>屏蔽 / 放开本机输入。</summary>
    public bool SetInputBlocked(bool blocked)
    {
        if (ChildSessionId == 0)
        {
            return false;
        }

        var ok = _window.SetInputBlocked(blocked);
        if (ok)
        {
            InputBlocked = blocked;
        }

        return ok;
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
        InputBlocked = false;
        Transition(SessionState.Failed);
    }

    /// <summary>注销会话并清理临时任务。</summary>
    public void Logoff()
    {
        if (ChildSessionId != 0)
        {
            ChildSessionApi.Logoff(ChildSessionId);
            _log($"已注销子会话 {ChildSessionId}");
        }

        _launcher.Delete(_taskName ?? string.Empty);
        _taskName = null;
        ChildSessionId = 0;
        InputBlocked = false;
        Transition(SessionState.LoggedOff);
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
