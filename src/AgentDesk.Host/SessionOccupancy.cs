using System.Diagnostics;
using AgentDesk.Core.Contract;

namespace AgentDesk.Host;

/// <summary>
/// 谁在抢这个唯一的 RDP 子会话。
/// <para>
/// Windows 的子会话同一时刻只认一个渲染客户端。豆包这类自带"画中画沙箱"的应用会在后台
/// 常驻一个 mstscax 宿主（本机实测是 <c>pip_main.exe</c>），它先占住会话，AgentDesk 再连就只剩
/// 16 秒握手超时——画面一直转圈，事件日志里是 <c>TcpEventConnectionTimeout 0x80004004</c>。
/// </para>
/// <para>
/// 检测方式就一条：**加载了 mstscax.dll 的进程**。AgentDesk 自己（控制台、Host、Session）除外。
/// 这条判据比按进程名猜可靠：占用方可能是 pip_main、mstsc、也可能是别的远程桌面工具。
/// </para>
/// </summary>
internal static class SessionOccupancy
{
    /// <summary>自己的进程，永远不算占用方。</summary>
    private static readonly string[] OurOwn =
    {
        "agentdesk", "agentdesk.desktop", "agentdesk.host", "agentdesk.session",
        "agentdesk.agent", "agentdesk.cli", "agentdesk.mcp",
    };

    /// <summary>系统进程：即便报告加载了 mstscax 也不是"另一个客户端"，别列出来吓人。</summary>
    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "svchost", "csrss", "winlogon", "dwm", "explorer", "lsass",
        "services", "smss", "wininit", "sihost", "fontdrvhost",
    };

    /// <summary>列出所有加载了 mstscax 的第三方进程。慢一点没关系，只在连不上时调。</summary>
    public static List<OccupantDto.Row> Find()
    {
        var rows = new List<OccupantDto.Row>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    var name = process.ProcessName;
                    if (Array.Exists(OurOwn, own => own.Equals(name, StringComparison.OrdinalIgnoreCase))
                        || SystemNames.Contains(name))
                    {
                        continue;
                    }

                    if (!HasRdpControl(process))
                    {
                        continue;
                    }

                    rows.Add(new OccupantDto.Row(
                        process.Id,
                        name,
                        process.SessionId,
                        SafeTitle(process),
                        SafePath(process)));
                }
                catch (Exception)
                {
                    // 进程正好退出、或权限不够读模块：跳过这一条，不能因为一个进程让整次检测失败。
                }
            }
        }

        return rows.OrderBy(row => row.Pid).ToList();
    }

    /// <summary>按 PID 结束一个占用方。只允许动 <see cref="Find"/> 报过的那类进程。</summary>
    public static (bool Ok, string Message) Kick(int pid)
    {
        if (pid <= 0)
        {
            return (false, "要给 pid。");
        }

        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return (false, $"PID {pid} 已经不在运行了，可能是它自己退了。");
        }

        using (process)
        {
            try
            {
                var name = process.ProcessName;
                if (Array.Exists(OurOwn, own => own.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    return (false, $"{name} 是 AgentDesk 自己的进程，不动它。");
                }

                if (SystemNames.Contains(name))
                {
                    return (false, $"{name} 是系统进程，不动它。");
                }

                if (!HasRdpControl(process))
                {
                    return (false, $"{name} {pid} 现在没有加载 RDP 控件，看着不像占用方（可能已经松手了），没动它。");
                }

                process.Kill();

                // 结束是异步的：等一会儿再说成功，否则会话还没释放，用户马上重连照样失败。
                if (!process.WaitForExit(3000))
                {
                    return (false, $"{name} {pid} 已发结束请求，3 秒内没退出来（可能卡在驱动或保存里）。");
                }

                return (true, $"已结束 {name} {pid}，它占着的子会话应该马上能接上。");
            }
            catch (Exception ex)
            {
                return (false, $"结束失败：{ex.Message}（可能需要管理员权限）");
            }
        }
    }

    private static bool HasRdpControl(Process process)
    {
        try
        {
            foreach (ProcessModule module in process.Modules)
            {
                if (module.ModuleName.Equals("mstscax.dll", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // 32/64 位混装、权限不足都会抛：当作"看不出来"，不当作占用。
        }

        return false;
    }

    private static string SafeTitle(Process process)
    {
        try { return process.MainWindowTitle ?? string.Empty; }
        catch (Exception) { return string.Empty; }
    }

    private static string SafePath(Process process)
    {
        try { return process.MainModule?.FileName ?? string.Empty; }
        catch (Exception) { return string.Empty; }
    }
}
