using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Mcp;

internal static partial class Tools
{
    private static (string Text, bool Failed) WaitUia(JsonElement arguments, string caller, string? name)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Clamp(Int(arguments, "timeoutSec") ?? 20, 1, 120));
        if (!HostWake.Ensure(Math.Min(15000, IpcClient.RemainingMs(deadline))))
            return ("后台服务未运行。", true);
        return Send(caller, Commands.AgentWaitUia, new
        {
            name,
            automationId = Str(arguments, "automationId"),
            window = Str(arguments, "window"),
            timeoutMs = Math.Max(200, IpcClient.RemainingMs(deadline) - 150),
            disappear = Bool(arguments, "gone"),
        }, deadline);
    }

    private static (string Text, bool Failed) Wait(JsonElement arguments, string caller)
    {
        // 按控件等：交给 Agent 内部轮询，一次往返，比反复拉窗口列表准。
        var uiaName = Str(arguments, "uia");
        var uiaId = Str(arguments, "automationId");
        if (uiaName is not null || uiaId is not null)
        {
            return WaitUia(arguments, caller, uiaName);
        }

        var window = Str(arguments, "window");
        var gone = Str(arguments, "gone");
        var state = Str(arguments, "state");
        var stable = Bool(arguments, "stable");
        if (window is null && gone is null && state is null && !stable)
        {
            return ("wait 至少给一个条件：window / gone / state / stable。", true);
        }

        var timeout = Math.Max(1, Int(arguments, "timeoutSec") ?? 30);
        var interval = Math.Max(100, Int(arguments, "intervalMs") ?? 400);
        var deadline = DateTime.UtcNow.AddSeconds(timeout);
        var started = DateTime.UtcNow;
        if (!HostWake.Ensure(Math.Min(15000, IpcClient.RemainingMs(deadline)))) return ("后台服务未运行。", true);
        var ipc = new IpcClient { ClientName = caller, DeadlineUtc = deadline };
        using var screen = stable ? new StableScreen() : null;

        while (DateTime.UtcNow < deadline)
        {
            if (window is not null && WaitProbe.WindowPresent(ipc, window))
            {
                return ($"窗口出现了：{window}（{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms）", false);
            }

            if (gone is not null && !WaitProbe.WindowPresent(ipc, gone))
            {
                return ($"窗口消失了：{gone}（{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms）", false);
            }

            if (state is not null)
            {
                if (WaitProbe.StateIs(ipc, state))
                {
                    return ($"状态到了：{state}（{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms）", false);
                }
            }

            if (screen?.Sample(ipc) == true)
                return ($"画面稳定了（{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms）", false);

            Thread.Sleep(Math.Min(interval, IpcClient.RemainingMs(deadline)));
        }

        return ($"等了 {timeout} 秒还没等到：{window ?? gone ?? state ?? "画面稳定"}。"
                 + "确认一下目标是不是真的会出现（agentdesk_windows 看现在有哪些窗口）。", true);
    }
}
