using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentDesk.Agent;

/// <summary>
/// 子会话每次登录时，Windows 的「跨设备接续」(CrossDeviceResume) 会弹一个
/// 「Windows 无法访问指定设备、路径或文件」的对话框。它跟我们的活儿没关系，
/// 但会一直压在桌面上、混进 <c>windows</c> 清单和截图里，agent 还得专门去关一次。
/// <para>
/// 这里在启动后 60 秒内盯几次，只认两种签名：标题里直接带 <c>CrossDeviceResume</c>，
/// 或者标题带中文提示 <b>且</b> 窗口归属进程就是 CrossDeviceResume.exe。
/// 命中就发 WM_CLOSE（等于点「确定」）。别的一概不碰——尤其不能只凭中文标题就关，
/// 子会话里 ShellExecute 被拒也会弹同款标题（见 docs\limitations.md）。
/// </para>
/// </summary>
internal static class LogonDialogSweeper
{
    private const uint WmClose = 0x0010;

    /// <summary>这个系统框正文里固定这句；实测标题栏常常是那个 exe 的路径。</summary>
    private const string LogonDialogTitle = "Windows 无法访问指定设备";

    private const string CrossDeviceResume = "CrossDeviceResume";

    /// <summary>
    /// 两种签名：
    /// <list type="number">
    /// <item>标题里直接出现 `CrossDeviceResume`（实测就是这个 exe 的完整路径）——够特异，直接认；</item>
    /// <item>标题是那句中文提示——光看标题会误伤 agent 自己 ShellExecute 被拒弹的框，
    /// 所以必须再确认归属进程确实是 CrossDeviceResume.exe。</item>
    /// </list>
    /// </summary>
    private static bool IsLogonDialog(IntPtr handle, string title)
    {
        if (title.Contains(CrossDeviceResume, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!title.Contains(LogonDialogTitle, StringComparison.Ordinal))
        {
            return false;
        }

        return BelongsToCrossDeviceResume(handle);
    }

    private static bool BelongsToCrossDeviceResume(IntPtr handle)
    {
        try
        {
            GetWindowThreadProcessId(handle, out var pid);
            if (pid == 0)
            {
                return false;
            }

            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return process.ProcessName.Contains(CrossDeviceResume, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // 进程已经退出、或者拿不到句柄：认不出就不动它。
            return false;
        }
    }

    public static void Start()
    {
        var thread = new Thread(Sweep) { IsBackground = true, Name = "LogonDialogSweeper" };
        thread.Start();
    }

    private static void Sweep()
    {
        WriteLog("登录对话框扫描启动（60 秒内每 2 秒看一次）");
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(2000);
            try
            {
                if (CloseFirstLogonDialog())
                {
                    WriteLog("关掉了一个「Windows 无法访问指定设备」的系统框（CrossDeviceResume 那类）");
                }
            }
            catch (Exception ex)
            {
                WriteLog("扫登录对话框出错：" + ex.Message);
            }
        }
    }

    private static bool CloseFirstLogonDialog()
    {
        var found = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle))
            {
                return true;
            }

            var cls = new StringBuilder(64);
            GetClassName(handle, cls, cls.Capacity);
            if (!string.Equals(cls.ToString(), "#32770", StringComparison.Ordinal))
            {
                return true;
            }

            var title = new StringBuilder(2048);
            GetWindowText(handle, title, title.Capacity);
            if (!IsLogonDialog(handle, title.ToString()))
            {
                return true;
            }

            found = handle;
            return false;
        }, IntPtr.Zero);

        if (found == IntPtr.Zero)
        {
            return false;
        }

        // 发出去才算数：PostMessage 返回 false 说明这条消息没进队列，
        // 窗口还在，这时候写「关掉了」就是日志说谎。
        if (!PostMessage(found, WmClose, IntPtr.Zero, IntPtr.Zero))
        {
            WriteLog($"发关闭消息失败（0x{found.ToInt64():X}），窗口应该还在");
            return false;
        }

        return true;
    }

    private static void WriteLog(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "agent");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "agent.log"),
                $"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch
        {
            // 日志写不了不影响功能。
        }
    }

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr handle, StringBuilder buffer, int length);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder buffer, int length);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
}
