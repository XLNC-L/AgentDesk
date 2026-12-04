using System.Diagnostics;
using System.Text;

namespace AgentDesk.Agent;

/// <summary>
/// 子会话内的进程管理：<c>ps</c> / <c>kill</c>。
/// <para>
/// 只作用于 Agent 自己所在的那个登录会话——"一台机器一个座位"意味着子会话里的
/// 进程就是 agent 能看见的全部世界，主会话的东西不在这里出现，也不该从这里动。
/// </para>
/// </summary>
internal static partial class AgentOps
{
    /// <summary>系统性命的进程：杀了轻则功能残缺，重则整个会话崩掉。</summary>
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "csrss", "winlogon", "services", "lsass", "smss", "wininit",
        "svchost", "sihost", "fontdrvhost", "dwm", "ctfmon", "audiodg", "wisvc",
    };

    private static int CurrentSessionId => Process.GetCurrentProcess().SessionId;

    /// <summary>子会话进程的一行。<see cref="Protected"/> 为 true 表示 kill 会拒（系统进程 / 需要 --force）。</summary>
    public sealed record ProcessRow(
        int Pid,
        string Name,
        int Session,
        string Title,
        double MemoryMb,
        string Started,
        bool Protected);

    /// <summary>列当前子会话里的进程。<paramref name="name"/> 为可选的包含匹配（不分大小写）。</summary>
    public static List<ProcessRow> ListProcesses(string? name)
    {
        var session = CurrentSessionId;
        var rows = new List<ProcessRow>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != session)
                    {
                        continue;
                    }

                    var processName = process.ProcessName;
                    if (!string.IsNullOrWhiteSpace(name)
                        && processName.IndexOf(name.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    rows.Add(new ProcessRow(
                        process.Id,
                        processName,
                        session,
                        SafeTitle(process),
                        Math.Round(process.WorkingSet64 / 1024d / 1024d, 1),
                        SafeStarted(process),
                        ProtectedProcesses.Contains(processName)
                        || processName.Equals("explorer", StringComparison.OrdinalIgnoreCase)));
                }
                catch (Exception)
                {
                    // 枚举过程中进程退出，SessionId / ProcessName 会抛，跳过这一条就行。
                }
            }
        }

        return rows.OrderByDescending(row => row.MemoryMb).ToList();
    }

    /// <summary>
    /// 结束子会话里的进程。一次只认 <paramref name="pid"/> 或 <paramref name="name"/> 之一；
    /// 按名字匹配到多个时默认只结束第一个，<paramref name="all"/> 才全清。
    /// </summary>
    public static (bool Ok, string Message) KillProcess(int pid, string? name, bool all, bool force, bool tree)
    {
        var session = CurrentSessionId;
        var targets = new List<Process>();

        if (pid > 0)
        {
            try
            {
                targets.Add(Process.GetProcessById(pid));
            }
            catch (ArgumentException)
            {
                return (false, $"没有 PID {pid} 这个进程，可能已经退出了。用 ps 再看一眼。");
            }
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.SessionId == session
                        && process.ProcessName.IndexOf(name.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        targets.Add(process);
                        continue;
                    }
                }
                catch (Exception)
                {
                    // 同上，进程正好在退出。
                }

                process.Dispose();
            }

            if (targets.Count == 0)
            {
                return (false, $"子会话里没有名字含「{name.Trim()}」的进程。用 ps 看看都有什么。");
            }

            // 按内存大的优先，先收拾真正占地方的。
            targets = targets
                .OrderByDescending(process =>
                {
                    try { return process.WorkingSet64; }
                    catch (Exception) { return 0L; }
                })
                .ToList();

            if (!all && targets.Count > 1)
            {
                var keep = targets.Count - 1;
                for (var index = 1; index < targets.Count; index++)
                {
                    targets[index].Dispose();
                }

                targets.RemoveRange(1, targets.Count - 1);
                var only = targets[0];
                var (okFirst, messageFirst) = KillOne(only, force, tree);
                return (okFirst,
                    (okFirst ? "已结束 " + messageFirst : messageFirst)
                    + (okFirst ? $"（同名还有 {keep} 个没动，要一起结束就加 --all）" : string.Empty));
            }
        }
        else
        {
            return (false, "要给 --pid，或者 --name 指定进程名。");
        }

        var done = new List<string>();
        var refused = new List<string>();
        foreach (var process in targets)
        {
            using (process)
            {
                var (ok, message) = KillOne(process, force, tree);
                if (ok)
                {
                    done.Add(message);
                }
                else
                {
                    refused.Add(message);
                }
            }
        }

        var builder = new StringBuilder();
        if (done.Count > 0)
        {
            builder.Append($"已结束 {done.Count} 个进程：{string.Join("、", done)}。");
        }

        if (refused.Count > 0)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(string.Join("；", refused)).Append('。');
        }

        return (done.Count > 0, builder.ToString());
    }

    private static (bool Ok, string Message) KillOne(Process process, bool force, bool tree)
    {
        int targetPid;
        string targetName;
        try
        {
            targetPid = process.Id;
            targetName = process.ProcessName;
        }
        catch (Exception ex)
        {
            return (false, $"取不到进程信息（{ex.Message}）");
        }

        var refusal = RefuseReason(process, targetPid, targetName, force);
        if (refusal is not null)
        {
            return (false, $"{targetName} {targetPid} 没动：{refusal}");
        }

        try
        {
            process.Kill(tree);
            // 结束是异步的：等一会儿再回话，别让调用方以为"杀了其实还在"。
            if (!process.WaitForExit(1500))
            {
                return (false, $"{targetName} {targetPid} 已发结束请求，但 1.5 秒内还没退出来（可能卡在保存或驱动里）");
            }
        }
        catch (Exception ex)
        {
            return (false, $"{targetName} {targetPid} 结束失败：{ex.Message}");
        }

        return (true, $"{targetName} {targetPid}");
    }

    private static string? RefuseReason(Process process, int pid, string name, bool force)
    {
        if (pid == Environment.ProcessId)
        {
            return "这是 Agent 自己，杀掉它 agent 就失联了";
        }

        int session;
        try
        {
            session = process.SessionId;
        }
        catch (Exception)
        {
            return "进程已经退出";
        }

        if (session != CurrentSessionId)
        {
            return $"它不在子会话里（会话 {session}），这里只能管子会话内的进程";
        }

        if (ProtectedProcesses.Contains(name))
        {
            return $"{name} 是系统关键进程，不动";
        }

        if (!force && name.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            return "explorer 是子会话的桌面外壳，结束之后桌面会空掉（不会自动重启）。确认要动就加 --force";
        }

        return null;
    }

    private static string SafeTitle(Process process)
    {
        try
        {
            return process.MainWindowTitle ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string SafeStarted(Process process)
    {
        try
        {
            return process.StartTime.ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch (Exception)
        {
            // 提权进程 / 系统进程的 StartTime 会抛"拒绝访问"，不给时间不影响判断。
            return string.Empty;
        }
    }
}
