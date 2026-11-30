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

    /// <summary>注销子会话。</summary>
    public static bool Logoff(uint sessionId)
    {
        return NativeMethods.WTSLogoffSession(IntPtr.Zero, sessionId, wait: true);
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
}
