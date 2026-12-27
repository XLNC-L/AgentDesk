using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AgentDesk.Session.Interop;

/// <summary>
/// 子会话能力的封装。所有方法都不抛异常，失败时返回 false 或抛 <see cref="InvalidOperationException"/> 由调用方决定。
/// </summary>
public static class ChildSessionApi
{
    /// <summary>当前进程是否以管理员身份运行。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>子会话功能是否已开启。</summary>
    public static bool IsEnabled(out bool enabled)
    {
        var ok = NativeMethods.WTSIsChildSessionsEnabled(out enabled);
        return ok;
    }

    /// <summary>
    /// 打开子会话能力。需要在启用之前调用一次；重复调用无害。
    /// 注意：家庭版无效（系统不支持），此时返回 false。
    /// </summary>
    public static bool Enable()
    {
        return NativeMethods.WTSEnableChildSessions(true);
    }

    /// <summary>
    /// 读取子会话 id。0 或 <see cref="uint.MaxValue"/> 表示当前没有有效子会话。
    /// </summary>
    public static bool TryGetId(out uint sessionId)
    {
        sessionId = 0;
        if (!NativeMethods.WTSGetChildSessionId(out sessionId))
        {
            return false;
        }

        return sessionId != 0 && sessionId != uint.MaxValue;
    }

    /// <summary>
    /// 请求注销子会话。<paramref name="wait"/> 为 false 时立刻返回，不等系统把会话拆干净——
    /// 会话里有程序不肯退出时，wait:true 能卡几十秒，而调用方是在处理 IPC 请求，
    /// 卡住期间控制台拿不到状态，画面只会一直停在"正在连接"。
    /// </summary>
    public static bool Logoff(uint sessionId, bool wait = false)
    {
        return NativeMethods.WTSLogoffSession(IntPtr.Zero, sessionId, wait);
    }

    // 单次 WTS 查询失败（包括权限或服务异常）不能作为注销成功的证据。
    public static bool ConfirmedGone(uint id)
    {
        if (id is 0 or uint.MaxValue || !Wts.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var list, out var count))
            return false;
        try
        {
            if (count == 0 || list == IntPtr.Zero) return false;
            for (int i = 0; i < count; i++)
            {
                if ((uint)Marshal.ReadInt32(list, i * Marshal.SizeOf<Wts.SessionInfo>()) == id) return false;
            }
            return true;
        }
        finally { Wts.WTSFreeMemory(list); }
    }

    /// <summary>会话是不是已经没了（注销完成或本来就查不到）。</summary>
    public static bool IsGone(uint sessionId)
    {
        var state = GetStateName(sessionId);
        return state is "Unknown" or "Down" or "Reset" or "Listen";
    }

    /// <summary>
    /// 读取会话的连接状态（Active / Disconnected / Listen ...）。
    /// 用来区分"会话还活着只是在挂着 RDP"和"会话已经被注销"。
    /// </summary>
    public static string GetStateName(uint sessionId)
    {
        var ok = Wts.WTSQuerySessionInformation(
            IntPtr.Zero, sessionId, Wts.ConnectState, out var buffer, out var bytes);
        if (!ok || buffer == IntPtr.Zero)
        {
            return "Unknown";
        }

        try
        {
            var state = Marshal.ReadInt32(buffer);
            return state switch
            {
                0 => "Active",
                1 => "Connected",
                2 => "ConnectQuery",
                3 => "Shadow",
                4 => "Disconnected",
                5 => "Idle",
                6 => "Listen",
                7 => "Reset",
                8 => "Down",
                9 => "Init",
                _ => "State" + state,
            };
        }
        finally
        {
            Wts.WTSFreeMemory(buffer);
        }
    }

    /// <summary>
    /// 列出会话里的进程名（不含扩展名）。用 WTS 枚举可以跨会话读取，
    /// 所以能判断这个残留子会话是"我们自己的"还是"别的程序（例如 BGI）的"。
    /// </summary>
    public static List<string> GetProcessNames(uint sessionId)
    {
        // 不能用 WTSEnumerateProcesses：它返回的 pProcessName 是裸指针，进程在枚举和读取之间
        // 退出时指针就失效，PtrToStringUni 会直接 AccessViolation（崩掉整个 Host）。
        // 改成托管遍历，逐进程 try/catch，宁可漏一个也绝不崩。
        var names = new List<string>();
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                if (process.SessionId != (int)sessionId)
                {
                    continue;
                }

                var name = process.ProcessName;
                if (!string.IsNullOrEmpty(name))
                {
                    names.Add(name);
                }
            }
            catch (Exception)
            {
                // 访问别人会话里的受保护进程会抛异常，跳过即可。
            }
            finally
            {
                process.Dispose();
            }
        }

        return names;
    }

    /// <summary>
    /// 这是个空壳会话吗：还挂在 WTS 里，但桌面早拆了。
    /// <para>
    /// 典型现场：日志断开后没注销干净，会话停在 Disconnected，里面只剩 csrss 和
    /// DefenderSessionHelper，dwm 已经不在了。这种会话 RDP 连进去只会撞到登录界面，
    /// 而被 <c>WTSGetChildSessionId</c> 读到时又会被当成"已有会话"复用，Agent 永远进不去。
    /// 正常会话一定有 dwm.exe，用这个当判据。
    /// </para>
    /// </summary>
    public static bool IsEmptyShell(uint sessionId)
    {
        var state = GetStateName(sessionId);
        if (state is "Unknown" or "Down" or "Reset" or "Listen")
        {
            // 这些状态本来就算已经没了，交给 IsGone 处理。
            return false;
        }

        var names = GetProcessNames(sessionId);
        return !names.Contains("dwm", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>子会话里是否已经有桌面外壳（登录完成的标志）。</summary>
    public static bool HasShell(uint sessionId)
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("explorer"))
        {
            try
            {
                if (process.SessionId == sessionId)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // 进程可能在枚举后立即退出，忽略。
            }
        }

        return false;
    }

    /// <summary>指定进程名是否存在于指定会话。</summary>
    public static bool HasProcess(uint sessionId, string processNameWithoutExtension)
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(processNameWithoutExtension))
        {
            try
            {
                if (process.SessionId == sessionId)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // 忽略枚举竞态。
            }
        }

        return false;
    }

    /// <summary>结束指定会话里的 explorer（会话不需要外壳时使用）。返回结束的数量。</summary>
    public static int KillShell(uint sessionId)
    {
        var killed = 0;
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("explorer"))
        {
            try
            {
                if (process.SessionId != sessionId)
                {
                    continue;
                }

                process.Kill();
                killed++;
            }
            catch (Exception)
            {
                // 无权限或已退出，忽略。
            }
        }

        return killed;
    }

    /// <summary>wtsapi32 的最小封装，只取"会话状态"和"会话内进程"两项。</summary>
    private static class Wts
    {
        public const int ConnectState = 8;

        [StructLayout(LayoutKind.Sequential)]
        public struct SessionInfo
        {
            public uint SessionId;
            public IntPtr WinStation;
            public int State;
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version,
            out IntPtr sessions, out int count);

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessInfo
        {
            public uint SessionId;
            public IntPtr ProcessName;
            public uint ProcessId;
            public IntPtr UserSid;
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSQuerySessionInformation(
            IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSEnumerateProcesses(
            IntPtr server, uint reserved, uint version, out IntPtr info, out uint count);

        [DllImport("wtsapi32.dll")]
        public static extern void WTSFreeMemory(IntPtr memory);
    }
}
