using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Cli;

internal static partial class Program
{
    // ------------------------------------------------------------ wait / diff

    /// <summary>
    /// 等一个条件成立：窗口出现、窗口消失、状态到位、或者画面不再变化。
    /// 比让 agent 拍脑袋 sleep 5 靠谱——条件满足就立刻返回。
    /// </summary>
    private static int RunWait(CommandLine line, string client)
    {
        // 等控件出现/消失：交给 Agent 内部轮询，一次往返。比在 CLI 里反复拉整棵控件树快得多。
        var wantUia = line.Get("uia");
        var wantUiaId = line.Get("automation-id") ?? line.Get("id");
        if (wantUia is not null || wantUiaId is not null)
        {
            var uiaDeadline = DateTime.UtcNow.AddSeconds(Math.Clamp(line.GetInt("timeout", 20), 1, 120));
            if (!HostWake.Ensure(Math.Min(15000, IpcClient.RemainingMs(uiaDeadline))))
            {
                Console.Error.WriteLine("后台服务没在运行（端点文件可能是旧的）。");
                return ExitNoHost;
            }

            var raw = new IpcClient { ClientName = client, DeadlineUtc = uiaDeadline }.SendRaw(Commands.AgentWaitUia, new
            {
                name = wantUia,
                automationId = wantUiaId,
                window = line.Get("window"),
                type = line.Get("type"),
                timeoutMs = Math.Max(200, IpcClient.RemainingMs(uiaDeadline) - 150),
                intervalMs = line.GetInt("interval", 250),
                disappear = line.Has("gone") || line.Has("off"),
            });

            using var document = JsonDocument.Parse(raw);
            var ok = ReadOk(raw);
            var message = Text(document.RootElement, "message");
            if (ok)
            {
                Console.Out.WriteLine(string.IsNullOrWhiteSpace(message) ? "控件到位了" : message);
                return ExitOk;
            }

            Console.Error.WriteLine(string.IsNullOrWhiteSpace(message) ? "没等到控件" : message);
            return ExitFailed;
        }

        var wantWindow = line.Get("window");
        var wantGone = line.Get("gone");
        var wantState = line.Get("state");
        var wantStable = line.Has("stable");

        if (wantWindow is null && wantGone is null && wantState is null && !wantStable)
        {
            Console.Error.WriteLine("wait 至少要给一个条件：");
            Console.Error.WriteLine("  --uia \"保存\"          等这个控件出现（按 UIA 名字，比坐标稳）");
            Console.Error.WriteLine("  --uia \"保存\" --gone   等这个控件消失");
            Console.Error.WriteLine("  --automation-id save  按自动化 id 等");
            Console.Error.WriteLine("  --window \"记事本\"     等这个窗口出现");
            Console.Error.WriteLine("  --gone \"记事本\"       等这个窗口消失");
            Console.Error.WriteLine("  --state Running       等会话状态变成这个值");
            Console.Error.WriteLine("  --stable              等画面不再变化（连续两次比较稳定）");
            Console.Error.WriteLine("可加 --timeout 30 --interval 400");
            return ExitUsage;
        }

        var timeout = Math.Max(1, line.GetInt("timeout", 30));
        var interval = Math.Max(100, line.GetInt("interval", 400));
        var deadline = DateTime.UtcNow.AddSeconds(timeout);

        IpcClient Ipc() => new() { ClientName = client, DeadlineUtc = deadline };

        if (!HostWake.Ensure(Math.Min(15000, IpcClient.RemainingMs(deadline))))
        {
            Console.Error.WriteLine("后台服务没在运行（端点文件可能是旧的）。");
            return ExitNoHost;
        }

        using var screen = wantStable ? new StableScreen() : null;
        var started = DateTime.UtcNow;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (wantWindow is not null && WaitProbe.WindowPresent(Ipc(), wantWindow))
                {
                    return Waited("窗口出现了", wantWindow, started);
                }

                if (wantGone is not null && !WaitProbe.WindowPresent(Ipc(), wantGone))
                {
                    return Waited("窗口消失了", wantGone, started);
                }

                if (wantState is not null && WaitProbe.StateIs(Ipc(), wantState))
                {
                    return Waited("状态到了", wantState, started);
                }

                if (screen?.Sample(Ipc()) == true)
                    return Waited("画面稳定了", "连续两次比较稳定", started);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("等待中出错：" + ex.Message);
                return ExitFailed;
            }

            Thread.Sleep(Math.Min(interval, IpcClient.RemainingMs(deadline)));
        }

        Console.Error.WriteLine($"等了 {timeout} 秒还没等到：" +
                                string.Join(" ", new[] { wantWindow, wantGone, wantState }.Where(s => s is not null)) +
                                (wantStable ? " 画面稳定" : string.Empty));
        return ExitFailed;
    }

    private static int Waited(string what, string detail, DateTime started)    {
        var ms = (DateTime.UtcNow - started).TotalMilliseconds;
        Console.Out.WriteLine($"{what}：{detail}（{ms:F0} ms）");
        return ExitOk;
    }

    /// <summary>这条异常是"Host 正在重启/已退出"，不是命令本身出错——等一会儿再看。</summary>
    private static bool IsHostRestarting(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                return true;
            }

            if (e.Message.Contains("Host 未运行", StringComparison.Ordinal)
                || e.Message.Contains("端点文件", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static int RunEnsure(CommandLine line, string client)    {
        var timeout = Math.Max(5, line.GetInt("timeout", 40));
        var started = DateTime.UtcNow;
        var deadline = started.AddSeconds(timeout);

        if (!HostWake.Ensure(Math.Min(timeout * 1000, 25000)))
        {
            Console.Error.WriteLine("后台服务没在运行，而且没能自己拉起来。");
            Console.Error.WriteLine("未能通过控制台或登录任务唤起服务，"
                + "先在控制台里点「启动并连接」，或者在设置里把后台常驻打开。");
            return ExitNoHost;
        }

        var askedStart = false;
        var lastState = "?";
        var hostGoneSince = DateTime.MinValue;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var ipc = new IpcClient { ClientName = client, DeadlineUtc = deadline };
                using var status = JsonDocument.Parse(ipc.SendRaw(Commands.Status, null));
                hostGoneSince = DateTime.MinValue;
                lastState = Text(status.RootElement, "state");

                if (string.Equals(lastState, "Running", StringComparison.OrdinalIgnoreCase))
                {
                    using var agent = JsonDocument.Parse(ipc.SendRaw(Commands.AgentStatus, null));
                    var connected = agent.RootElement.TryGetProperty("connected", out var value)
                                    && value.ValueKind == JsonValueKind.True;
                    if (connected)
                    {
                        Console.Out.WriteLine(
                            $"就绪：会话 {lastState}，Agent 已连上（{(DateTime.UtcNow - started).TotalSeconds:0.#} 秒）。可以开始下令了。");
                        return ExitOk;
                    }
                }
                else if (!askedStart)
                {
                    askedStart = true;
                    using var reply = JsonDocument.Parse(ipc.SendRaw(Commands.Start, null));
                    var ok = reply.RootElement.TryGetProperty("ok", out var okValue)
                             && okValue.ValueKind == JsonValueKind.True;
                    var message = Text(reply.RootElement, "message");

                    // 控制台不在时 start 会直接失败：没人接的挂号只会白等，赶紧收手。
                    if (!ok)
                    {
                        Console.Error.WriteLine("没法自己建会话：" + message);
                        return ExitFailed;
                    }

                    Console.Out.WriteLine($"会话当前是 {lastState}：{message}");
                }
            }
            catch (Exception ex) when (IsHostRestarting(ex))
            {
                // 建会话时控制台会重启 Host：端点文件有一两秒空档，
                // 这时候判失败是误报，接着等就是了（超过 10 秒才算真出问题）。
                if (hostGoneSince == DateTime.MinValue)
                {
                    hostGoneSince = DateTime.UtcNow;
                    Console.Out.WriteLine("后台服务正在重启（端点文件暂时没有），接着等…");
                }
                else if ((DateTime.UtcNow - hostGoneSince).TotalSeconds > 10)
                {
                    Console.Error.WriteLine("后台服务重启后一直没回来，停了。");
                    return ExitNoHost;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("等待中出错：" + ex.Message);
                return ExitFailed;
            }

            Thread.Sleep(Math.Min(1200, IpcClient.RemainingMs(deadline)));
        }

        Console.Error.WriteLine($"等了 {timeout} 秒还没就绪（会话 {lastState}）。");
        Console.Error.WriteLine("用 status 看缺哪一环：Host 没起 → 控制台点启动；会话起不来 → 看环境自检。");
        return ExitFailed;
    }
}
