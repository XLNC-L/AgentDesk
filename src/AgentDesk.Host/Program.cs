using AgentDesk.Core;
using AgentDesk.Core.Contract;
using AgentDesk.Host.Agent;
using AgentDesk.Host.Ipc;
using AgentDesk.Session;
using AgentDesk.Session.Interop;
using AgentDesk.Session.Viewer;

namespace AgentDesk.Host;

internal static class Program
{
    private const string MutexName = @"Global\AgentDesk.Host.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk");
        Logger.Init(Path.Combine(local, "logs", "host.log"));

        Logger.Write($"pid={Environment.ProcessId} elevated={ChildSessionApi.IsElevated()}");

        if (!ChildSessionApi.IsElevated())
        {
            Logger.Write("Host 需要管理员权限（检查 app.manifest 是否生效）");
            return 1;
        }

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var created);
        if (!created)
        {
            Logger.Write("已有一个 AgentDesk.Host 在运行，本次退出");
            return 2;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var window = new RdpHostWindow();
        var controller = new SessionController(window, BuildOptions(), Logger.Write);
        controller.StateChanged += state => Logger.Write("状态 -> " + state);

        // Agent 通道必须在拉起 Agent 之前就准备好（Agent 连的是端点文件里的端口）。
        var agentChannel = new AgentChannel(Logger.Write);
        agentChannel.Start();

        var server = new IpcServer(
            controller,
            agentChannel,
            Logger.Write,
            () => Application.Exit(),
            Path.Combine(local, "shots"));
        server.Start();

        window.Shown += async (_, _) =>
        {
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
        var guard = new System.Windows.Forms.Timer { Interval = 3000 };
        guard.Tick += (_, _) =>
        {
            if (controller.State is not (SessionState.Running or SessionState.Ready or SessionState.Launching))
            {
                return;
            }

            if (!ChildSessionApi.TryGetId(out var sessionId))
            {
                controller.MarkLost("子会话已不存在（可能被注销或 RDP 连接已断开）");
                return;
            }

            // 会话还在但已经断开（Disc）：进程可能还活着，但画面和输入都没了，不能继续报 Running。
            var state = ChildSessionApi.GetStateName(sessionId);
            if (state is "Disconnected" or "Down")
            {
                controller.MarkLost($"子会话 {sessionId} 已断开连接（{state}）");
            }
        };
        guard.Start();

        window.FormClosing += (_, _) =>
        {
            guard.Stop();
            server.Stop();
            agentChannel.Stop();
            try
            {
                controller.Logoff();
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
        };
    }

    private static string ResolveAgentPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "AgentDesk.Agent.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AgentDesk.Agent", "bin", "Release", "net8.0-windows", "AgentDesk.Agent.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AgentDesk.Agent", "bin", "Debug", "net8.0-windows", "AgentDesk.Agent.exe")),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return candidates[0];
    }
}
