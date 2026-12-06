using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentDesk.Agent;

/// <summary>
/// 子会话每次登录时，Windows 的「跨设备接续」(CrossDeviceResume) 会弹一个
/// 「Windows 无法访问指定设备、路径或文件」的对话框。它跟我们的活儿没关系，
/// 但会一直压在桌面上、混进 <c>windows</c> 清单和截图里，agent 还得专门去关一次。
/// <para>
/// 这里在启动后 60 秒内盯几次：只认「类名 #32770 + 标题含固定字样」的组合，
/// 命中就发 WM_CLOSE（等于点「确定」）。别的一概不碰。
/// </para>
/// </summary>
internal static class LogonDialogSweeper
{
    private const uint WmClose = 0x0010;

    /// <summary>这个系统框的标题（中文版正文固定这句；实测标题常常是那个 exe 的路径）。</summary>
    private const string LogonDialogTitle = "Windows 无法访问指定设备";

    private const string CrossDeviceResume = "CrossDeviceResume";

    /// <summary>
    /// 实测抓到的那个框：类名 <c>#32770</c>，标题是
    /// <c>C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe</c>，
    /// 中文提示在正文里不在标题上。两种签名都认。
    /// </summary>
    private static bool IsLogonDialogTitle(string title) =>
        title.Contains(CrossDeviceResume, StringComparison.OrdinalIgnoreCase)
        || title.Contains(LogonDialogTitle, StringComparison.Ordinal);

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

            var title = new StringBuilder(512);
            GetWindowText(handle, title, title.Capacity);
            if (!IsLogonDialogTitle(title.ToString()))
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

        PostMessage(found, WmClose, IntPtr.Zero, IntPtr.Zero);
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
}
