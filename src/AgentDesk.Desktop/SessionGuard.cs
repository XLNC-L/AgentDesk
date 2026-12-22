using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using AgentDesk.Core;

namespace AgentDesk.Desktop;

/// <summary>
/// 会话归属护栏：控制台只能待在用户自己的桌面上。
/// <para>
/// 一旦控制台进程落进分身会话，那个会话就被它占着，RDP 连不进来只能另建一个，
/// 于是 Agent 在旧会话、画面在新会话，抓屏直接 BitBlt 失败（错误码 0）。
/// 现场记录：16:55 的实例跑在会话 5，17:14 的实例在会话 1，RDP 实际打开的是会话 7。
/// </para>
/// <para>
/// 另外单实例互斥用的是 <c>Local\</c> 命名空间，而 <c>Local\</c> 按会话隔离——
/// 两个不同会话里的实例互相看不见，都会认为自己是唯一。跨会话这一层在这里兜住。
/// </para>
/// </summary>
internal static class SessionGuard
{
    /// <summary>物理桌面（本机屏幕）所在的会话号。RDP 连进来的会话拿不到这个号。</summary>
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    private static string NoticePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk",
        "notice.txt");

    /// <summary>当前进程所在的会话号；读不到返回 0。</summary>
    public static int CurrentSessionId
    {
        get
        {
            try
            {
                return Process.GetCurrentProcess().SessionId;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// 启动早期调用。true = 可以继续；false = 这次是在分身会话里被拉起来的，必须退出。
    /// </summary>
    public static bool EnsureOnUserDesktop()
    {
        var self = CurrentSessionId;
        var childIds = CollectAgentSessions();
        var marker = ChildSessionMarker.Read();
        if (marker != 0)
        {
            childIds.Add((int)marker);
        }

        // 第一道：控制台只能待在物理桌面那个会话里。
        // 计划任务是"登录时触发"，而分身会话（RDP 连进来的）也算一次登录，所以每次建会话都会
        // 在分身里被拉起一份。以前只认标记文件，标记一丢（注销时会被清掉）就漏——现场漏进来的
        // 那个还顺手把用户桌面上的控制台杀掉了。这里改成拿物理桌面会话号硬比，绕不过去。
        var consoleId = (int)WTSGetActiveConsoleSessionId();
        if (consoleId != 0 && self != consoleId)
        {
            App.Log($"这次在非物理桌面会话 {self} 里启动（物理桌面是 {consoleId}）：控制台不能待在这儿，退出");
            WriteNotice(
                $"AgentDesk 刚才在会话 {self} 里被登录任务拉起，已经自动退出。\n" +
                $"控制台只该跑在物理桌面（会话 {consoleId}），否则会和分身抢那个唯一的会话名额、把界面挤掉。");
            return false;
        }

        // 第二道：标记文件或 Agent 进程说这个会话是分身，也别待。
        if (childIds.Contains(self))
        {
            App.Log($"这次是在分身会话 {self} 里启动的：控制台不能待在分身里，退出");
            WriteNotice(
                $"AgentDesk 刚才在分身会话 {self} 里被拉起，已经自动退出。\n" +
                "控制台必须跑在你自己的桌面上，否则分身会被它占住，画面和 Agent 会分家。");
            return false;
        }

        // 只清理"误入分身会话"的控制台。别的会话里的控制台一律不碰——
        // 那是用户自己正开着的窗口，跨会话乱杀过一次，把正在用的界面直接杀没了。
        SweepClientsInChildSessions(childIds);
        return true;
    }

    /// <summary>上次因为上错车被拦下的提示，读一次就删掉。</summary>
    public static string? TakeNotice()
    {
        try
        {
            if (!File.Exists(NoticePath))
            {
                return null;
            }

            var text = File.ReadAllText(NoticePath).Trim();
            File.Delete(NoticePath);
            return text.Length == 0 ? null : text;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>只返回当前还跑着 Agent 的会话。磁盘标记可能滞后，不能用来决定是否连接画面。</summary>
    internal static HashSet<int> CollectAgentSessions()
    {
        var ids = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName("AgentDesk.Agent"))
        {
            try
            {
                ids.Add(process.SessionId);
            }
            catch (Exception)
            {
                // 进程刚好退出，跳过。
            }
            finally
            {
                process.Dispose();
            }
        }

        return ids;
    }

    /// <summary>把误入分身会话的旧控制台清掉，别让它继续占着那个会话。</summary>
    private static void SweepClientsInChildSessions(HashSet<int> childIds)
    {
        if (childIds.Count == 0)
        {
            return;
        }

        foreach (var process in Process.GetProcessesByName("AgentDesk"))
        {
            try
            {
                if (process.Id == Environment.ProcessId || !childIds.Contains(process.SessionId))
                {
                    continue;
                }

                App.Log($"发现控制台跑在分身会话 {process.SessionId}（PID {process.Id}），结束它");
                process.Kill();
                process.WaitForExit(3000);
            }
            catch (Exception ex)
            {
                App.Log($"清理分身会话里的控制台失败（PID {process.Id}）：{ex.GetBaseException().Message}");
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static void WriteNotice(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(NoticePath)!);
            File.WriteAllText(NoticePath, text);
        }
        catch (Exception)
        {
            // 提示写不进去不影响退出。
        }
    }
}