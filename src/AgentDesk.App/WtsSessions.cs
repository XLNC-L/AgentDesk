using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentDesk.App;

/// <summary>
/// 只读地看一眼"本用户还有没有别的会话挂着"。
/// <para>
/// 关窗确认里要用它兜底：后台服务已经不在（问不到 status），但子会话可能还以
/// "断开未注销"的形态占着 NTUSER.DAT。这里只枚举，不注销——注销仍然交给 Host，
/// 免得控制台自己拿捏不准把当前桌面也一起干掉。
/// </para>
/// </summary>
internal static class WtsSessions
{
    /// <summary>本进程所在的会话号（永远是安全白名单里的那一个）。</summary>
    public static int CurrentSessionId => Process.GetCurrentProcess().SessionId;

    /// <summary>当前用户名里还开着的、但不是本进程所在会话的那几个会话号。</summary>
    public static IReadOnlyList<int> OtherSessionsOfCurrentUser()
    {
        var result = new List<int>();
        var current = CurrentSessionId;
        var user = Environment.UserName;

        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buffer, out var count))
        {
            return result;
        }

        try
        {
            var size = Marshal.SizeOf<WtsSessionInfo>();
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<WtsSessionInfo>(new IntPtr(buffer.ToInt64() + (long)index * size));
                if (item.SessionId == current || item.SessionId == 0)
                {
                    continue;
                }

                if (QueryUserName(item.SessionId) == user)
                {
                    result.Add(item.SessionId);
                }
            }
        }
        finally
        {
            WTSFreeMemory(buffer);
        }

        return result;
    }

    private static string? QueryUserName(int sessionId)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, 5 /* WTSUserName */, out var buffer, out var bytes))
        {
            return null;
        }

        try
        {
            return bytes <= 1 ? null : Marshal.PtrToStringUni(buffer, bytes / 2 - 1);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo
    {
        public int SessionId;
        public IntPtr WinStationName;
        public int State;
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
