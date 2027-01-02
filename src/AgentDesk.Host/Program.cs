using System.Text.Json;
using AgentDesk.Core;
using AgentDesk.Core.Contract;
using AgentDesk.Host.Agent;
using AgentDesk.Host.Gateway;
using AgentDesk.Host.Ipc;
using AgentDesk.Session;
using AgentDesk.Session.Interop;
using AgentDesk.Session.Launcher;
using AgentDesk.Session.Viewer;

namespace AgentDesk.Host;

internal static class Program
{

    [STAThread]
    private static int Main(string[] args)
    {
        // 自检探针的子进程形态：在初始化日志、互斥体、任何服务之前就退出去。
        // 这里只做一次计划任务注册，结果用退出码和标准输出回报给父进程。
        if (args.Length > 0 && string.Equals(args[0], TaskLauncher.ProbeArgument, StringComparison.OrdinalIgnoreCase))
        {
            return TaskLauncher.RunProbeWorker();
        }

        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk");
        Logger.Init(Path.Combine(local, "logs", "host.log"));

        Logger.Write($"pid={Environment.ProcessId} elevated={ChildSessionApi.IsElevated()}");

        if (!ChildSessionApi.IsElevated())
        {
            Logger.Write("Host 需要管理员权限（检查 app.manifest 是否生效）");
            return 1;
        }

        using var mutex = new Mutex(initiallyOwned: true, HostLifetime.MutexName, out var created);
        if (!created)
        {
            Logger.Write("已有一个 AgentDesk.Host 在运行，本次退出");
            return 2;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var window = new RdpHostWindow();
        // IPC 可能在 Application.Run 前收到第一条命令，先在 STA 线程上创建调度用的句柄。
        _ = window.Handle;
        var controller = new SessionController(window, BuildOptions(), Logger.Write);
        controller.StateChanged += state => Logger.Write("状态 -> " + state);

        // 后台常驻：登录时就起来，但先不建会话（省得白占每用户唯一那个子会话名额）。
        // agent 的第一条命令到了才由 IpcServer 触发建会话，之后再一直保持。
        var background = args.Any(arg => string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase));

        // Agent 通道必须在拉起 Agent 之前就准备好（Agent 连的是端点文件里的端口）。
        var agentChannel = new AgentChannel(Logger.Write);
        agentChannel.Start();

        if (background)
        {
            controller.RecoverSession();
        }

        var server = new IpcServer(
            controller,
            agentChannel,
            Logger.Write,
            () => Application.Exit(),
            Path.Combine(local, "shots"),
            onDemandSession: background);
        server.Start();

        // 给非 C# 调用方的 HTTP 口（curl / Python / 网页 fetch）。
        var gateway = new HttpGateway(
            (command, arguments, caller) => server.DispatchExternal(command, arguments, caller),
            Logger.Write);
        gateway.Start();

        window.Shown += async (_, _) =>
        {
            if (background)
            {
                Logger.Write("后台常驻模式：先不建会话，等 agent 的命令来了再建");
                return;
            }

            try
            {
                await controller.StartAsync();
            }
            catch (Exception ex)
            {
                Logger.Write("启动会话失败：" + ex.GetBaseException().Message);
            }
        };

        // 健康检查：子会话可能被系统注销（锁屏、RDP 连接断掉等），Host 必须知道，不能一直报 Running。
        // 顺带盯 Agent：会话还在、Agent 掉了（进程被关或崩了）就补一次，不然界面永远停在"Agent 未连入"。
        var lastAgentRevive = DateTime.MinValue;
        var lastSessionState = string.Empty;
        var lastRecover = DateTime.MinValue;
        var lastRetarget = DateTime.MinValue;
        var standby = new StandbyMemory();
        var guard = new System.Windows.Forms.Timer { Interval = 3000 };
        guard.Tick += async (_, _) =>
        {
            var idle = controller.ChildSessionId == 0 &&
                controller.State is SessionState.Idle or SessionState.LoggedOff;
            if (standby.ShouldRelease(idle, Environment.TickCount64))
                StandbyMemory.Release(Logger.Write);

            // 上一轮等会话超时，只有会话确实出现了才恢复，避免用残留 id 反复重连。
            if (controller.State == SessionState.Failed
                && controller.LastError is { } error
                && error.Contains("超时", StringComparison.Ordinal)
                && ChildSessionApi.TryGetId(out var recoveredId)
                && !ChildSessionApi.IsGone(recoveredId)
                && (!background || ChildSessionApi.GetStateName(recoveredId) != "Disconnected")
                && DateTime.Now - lastRecover > TimeSpan.FromSeconds(5))
            {
                lastRecover = DateTime.Now;
                Logger.Write("会话已经出现，但上一轮等待超时了，重新走一遍启动流程");
                try
                {
                    await controller.StartAsync(connectFromHost: background);
                }
                catch (Exception ex)
                {
                    Logger.Write("重试启动失败：" + ex.GetBaseException().Message);
                }

                return;
            }

            if (controller.State is (SessionState.Idle or SessionState.Failed or SessionState.LoggingOff) && controller.ChildSessionId != 0)
            {
                controller.CheckPendingLogoff();
            }

            if (controller.State is not (SessionState.Running or SessionState.Ready or SessionState.Launching))
            {
                return;
            }

            if (!ChildSessionApi.TryGetId(out var sessionId))
            {
                // Windows 内直接注销也应走正常注销收尾。只断开 RDP 时会话仍在。
                controller.CheckPendingLogoff();
                return;
            }

            // 子会话换了人：系统报的 id 和 Host 记录的不一致，说明旧会话被注销、控制台另建了一个。
            // 这时 Agent 还留在旧会话里——人看新会话的画面、Agent 在旧会话里点，两边全是空操作。
            // 按系统为准把 Agent 挪过去，这是"自愈"里最要紧的一条。
            if (controller.ChildSessionId != 0
                && sessionId != controller.ChildSessionId
                && DateTime.Now - lastRetarget > TimeSpan.FromSeconds(15))
            {
                lastRetarget = DateTime.Now;
                Logger.Write($"系统子会话 {sessionId} 与记录 {controller.ChildSessionId} 不一致，把 Agent 挪过去");
                try
                {
                    if (!await controller.RetargetAsync(sessionId))
                    {
                        Logger.Write("改判后 Agent 没起来，等下一轮再看");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Write("改判失败：" + ex.GetBaseException().Message);
                }

                return;
            }

            controller.ObserveTrayApps();

            // 会话断开（Disconnected）是正常的：控制台的画面窗口关掉/重连时都会短暂断开，
            // 子会话本身还活着、Agent 还在跑，不能当成"会话没了"。只有会话真的不存在才算丢失。
            var state = ChildSessionApi.GetStateName(sessionId);
            if (!string.Equals(state, lastSessionState, StringComparison.Ordinal))
            {
                lastSessionState = state;
                Logger.Write($"会话 {sessionId} 状态 -> {state}");
            }

            if (controller.State == SessionState.Running && !agentChannel.Status().Connected
                && DateTime.Now - lastAgentRevive > TimeSpan.FromSeconds(15))
            {
                lastAgentRevive = DateTime.Now;
                Logger.Write($"会话 {sessionId} 里的 Agent 不在了，尝试补拉起");
                try
                {
                    await controller.RelaunchAgentAsync();
                }
                catch (Exception ex)
                {
                    Logger.Write("补拉起 Agent 异常：" + ex.GetBaseException().Message);
                }
            }
        };
        guard.Start();

        window.FormClosing += (_, _) =>
        {
            guard.Stop();
            gateway.Stop();
            server.Stop();
            agentChannel.Stop();
            try
            {
                controller.Logoff(shuttingDown: true);
            }
            catch (Exception ex)
            {
                Logger.Write("注销失败：" + ex.Message);
            }
        };

        Application.Run(window);
        return 0;
    }

    private static SessionOptions BuildOptions()
    {
        var bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

        // 子会话尺寸必须等于主屏，否则同一用户的两个 explorer 会争同一份图标缓存，形成对刷。
        return SessionOptions.ForPrimaryDisplay(bounds.Width, bounds.Height) with
        {
            TargetPath = ResolveAgentPath(),
            TargetArguments = string.Empty,
            ReadCredential = ReadSessionCredential,
        };
    }

    /// <summary>
    /// 读控制台存下来的子会话登录凭据（<c>ui.json</c> 里的 SessionPasswordCipher，DPAPI 当前用户加密）。
    /// <para>
    /// 后台常驻时是 Host 自己去连子会话，控制台那时候可能根本没开。Host 不送凭据，
    /// 控件就停在登录界面干等——没有 explorer、20 秒后被判"会话没起来"、拉 Agent 也拉不进去。
    /// 现场症状就是窗口一直"正在准备子会话…"、画面全黑、桌面起不来。
    /// </para>
    /// 读不到就退回空凭据，行为与改动前一致（让系统的凭据框出来）。
    /// </summary>
    private static (string Domain, string UserName, string Password) ReadSessionCredential()
    {
        var userName = Environment.UserName;
        var domain = Environment.UserDomainName;
        if (string.IsNullOrWhiteSpace(domain) || domain == userName)
        {
            domain = Environment.MachineName;
        }

        try
        {
            var uiFile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "ui.json");
            if (!File.Exists(uiFile))
            {
                Logger.Write("没找到 ui.json，子会话凭据为空（会退回凭据框）");
                return (domain, userName, string.Empty);
            }

            using var document = JsonDocument.Parse(File.ReadAllText(uiFile));
            if (!document.RootElement.TryGetProperty("SessionPasswordCipher", out var cipherNode)
                || cipherNode.ValueKind != JsonValueKind.String)
            {
                Logger.Write("ui.json 里没有 SessionPasswordCipher，子会话凭据为空");
                return (domain, userName, string.Empty);
            }

            var password = Secret.Unprotect(cipherNode.GetString() ?? string.Empty);
            Logger.Write(string.IsNullOrEmpty(password)
                ? "ui.json 里的子会话密码解不开（换了用户或换了机器），退回凭据框"
                : $"已取到子会话登录密码（{domain}\\{userName}）");
            return (domain, userName, password);
        }
        catch (Exception ex)
        {
            Logger.Write("读取子会话凭据失败：" + ex.GetBaseException().Message);
            return (domain, userName, string.Empty);
        }
    }

    private static string ResolveAgentPath()
    {
        // 部署后 Agent 和 Host 在同一个目录，这一条最常用。
        var direct = Path.Combine(AppContext.BaseDirectory, "AgentDesk.Agent.exe");
        if (File.Exists(direct))
        {
            return direct;
        }

        // 开发态 Agent 在另一个项目的 bin 下。TFM 现在带 Windows SDK 版本号
        // （net8.0-windows10.0.19041.0），写死目录名会在改 TFM 那一刻悄悄指到旧 exe 上——
        // 表现是"新命令怎么还是未知命令"。所以按前缀匹配，取最新的那个。
        var projectBin = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AgentDesk.Agent", "bin"));

        foreach (var configuration in new[] { "Release", "Debug" })
        {
            var root = Path.Combine(projectBin, configuration);
            if (!Directory.Exists(root))
            {
                continue;
            }

            var exe = Directory.GetDirectories(root, "net8.0-windows*")
                .Select(dir => Path.Combine(dir, "AgentDesk.Agent.exe"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();

            if (exe is not null)
            {
                return exe;
            }
        }

        return direct;
    }
}
