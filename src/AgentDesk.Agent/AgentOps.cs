using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AgentDesk.Agent;

/// <summary>
/// 在子会话内执行的"手和眼"。
/// 因为进程本身就在子会话的窗口站/桌面上，这些 API 天然只作用于子会话，不碰主桌面。
/// </summary>
internal static class AgentOps
{
    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr deviceContext);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint operation);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowProc callback, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, System.Text.StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    private delegate bool EnumWindowProc(IntPtr window, IntPtr parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>抓整屏（虚拟桌面范围）到 PNG。</summary>
    public static string Capture(string path)
    {
        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        var destination = graphics.GetHdc();
        var source = GetDC(IntPtr.Zero);
        try
        {
            if (!BitBlt(destination, 0, 0, width, height, source, left, top, SrcCopy | CaptureBlt))
            {
                throw new InvalidOperationException("BitBlt 失败，错误码 " + Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, source);
            graphics.ReleaseHdc(destination);
        }

        // 预览时会用固定路径反复覆盖，可能撞上读取方持有文件；重试三次足够。
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                bitmap.Save(path, ImageFormat.Png);
                return path;
            }
            catch (Exception) when (attempt < 3)
            {
                Thread.Sleep(60);
            }
        }

        bitmap.Save(path, ImageFormat.Png);
        return path;
    }

    /// <summary>枚举顶层可见窗口，给出 agent 判断当前界面所需的最小信息。</summary>
    public static JsonElement ListWindows()
    {
        var list = new List<object>();

        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window))
            {
                return true;
            }

            var title = new System.Text.StringBuilder(512);
            GetWindowText(window, title, title.Capacity);
            if (title.Length == 0)
            {
                return true;
            }

            var className = new System.Text.StringBuilder(256);
            GetClassName(window, className, className.Capacity);

            GetWindowRect(window, out var rect);
            GetWindowThreadProcessId(window, out var processId);

            list.Add(new
            {
                handle = window.ToInt64(),
                title = title.ToString(),
                @class = className.ToString(),
                pid = processId,
                x = rect.Left,
                y = rect.Top,
                width = rect.Right - rect.Left,
                height = rect.Bottom - rect.Top,
            });
            return true;
        }, IntPtr.Zero);

        return JsonSerializer.SerializeToElement(list);
    }

    /// <summary>
    /// 执行一条 Agent 命令。参数已解析好，返回 (成功, 说明)。
    /// </summary>
    public static (bool Ok, string Message) Execute(string command, JsonElement arguments)
    {
        switch (command)
        {
            case "capture":
                var path = arguments.GetProperty("path").GetString() ?? DefaultShotPath();
                return (true, Capture(path));

            case "move":
                NativeInput.MoveTo(Require(arguments, "x"), Require(arguments, "y"));
                return (true, "已移动指针");

            case "click":
                NativeInput.Click(
                    Require(arguments, "x"),
                    Require(arguments, "y"),
                    arguments.TryGetProperty("button", out var button) ? button.GetString() ?? "left" : "left");
                return (true, "已点击");

            case "type":
                NativeInput.TypeText(arguments.GetProperty("text").GetString() ?? string.Empty);
                return (true, "已输入文本");

            case "key":
                NativeInput.PressCombo(arguments.GetProperty("keys").GetString() ?? throw new ArgumentException("缺少 keys。"));
                return (true, "已发送组合键");

            case "shell":
                var imagePath = arguments.GetProperty("path").GetString() ?? throw new ArgumentException("缺少 path。");
                var commandLine = arguments.TryGetProperty("arguments", out var extra) ? extra.GetString() ?? string.Empty : string.Empty;
                // 不用 UseShellExecute：ShellExecuteEx 在子会话里会因找不到交互式 shell 状态报 InvalidOperationException。
                // CreateProcess（UseShellExecute=false）会自行在 PATH 里找 exe，也不需要关联程序。
                var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = imagePath,
                    Arguments = commandLine,
                    UseShellExecute = false,
                });
                return (true, $"已启动 {imagePath}（pid={(process?.Id.ToString() ?? "未知")}）");

            default:
                return (false, "未知命令：" + command);
        }
    }

    private static int Require(JsonElement arguments, string name)
    {
        return (int)Math.Round(arguments.GetProperty(name).GetDouble());
    }

    private static string DefaultShotPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk", "shots", $"agent-{DateTime.Now:HHmmss}.png");
}
