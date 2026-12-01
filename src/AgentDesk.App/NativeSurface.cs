using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentDesk.App;

/// <summary>
/// 原生画面窗口的"遥控器"。
/// <para>
/// 画面本身由 <c>AgentDesk.Surface.exe</c> 提供：它拿着 RDP 控件连子会话，
/// 再把控件窗口 SetParent 到控制台窗口里，成为画面区的一块子窗口。
/// 这个类只负责启动它、找到它的窗口句柄、跟着布局移动它、必要时显示或隐藏。
/// </para>
/// </summary>
internal sealed class NativeSurface
{
    private const int WmAppBounds = 0x8000 + 1;
    private const int WmAppVisible = 0x8000 + 2;
    private const int WmAppPip = 0x8000 + 3;
    private const int WmAppBadge = 0x8000 + 5;

    private Process? _process;

    public IntPtr Handle { get; private set; }

    public int ProcessId => _process is { HasExited: false } ? _process.Id : 0;

    public bool IsRunning => _process is { HasExited: false } && Handle != IntPtr.Zero;

    public string? LastError { get; private set; }

    /// <summary>启动画面进程并等它把窗口创建好。父窗口不存在时返回 false。</summary>
    public bool Start(IntPtr parent, int x, int y, int width, int height, int desktopWidth, int desktopHeight)
    {
        if (IsRunning)
        {
            SetBounds(x, y, width, height);
            return true;
        }

        var executable = Resolve();
        if (!File.Exists(executable))
        {
            LastError = "找不到画面进程：" + executable;
            return false;
        }

        try
        {
            _process = Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executable),
                Arguments = $"--parent 0x{parent.ToInt64():X} --x {x} --y {y} --w {width} --h {height} " +
                            $"--desktop-w {desktopWidth} --desktop-h {desktopHeight}",
            });
        }
        catch (Exception exception)
        {
            LastError = "启动画面进程失败：" + exception.Message;
            return false;
        }

        if (_process is null)
        {
            LastError = "画面进程没有起来";
            return false;
        }

        // 等它建窗口（进程启动 + WinForms 初始化大约 300-600 ms）。
        for (var attempt = 0; attempt < 60; attempt++)
        {
            Thread.Sleep(100);
            var handle = FindWindow(_process.Id);
            if (handle != IntPtr.Zero)
            {
                Handle = handle;
                LastError = null;
                return true;
            }

            if (_process.HasExited)
            {
                LastError = "画面进程已退出，看图面日志 surface.log。";
                return false;
            }
        }

        LastError = "画面进程 6 秒内没有建出窗口。";
        return false;
    }

    /// <summary>告诉画面窗口摆到屏幕上的哪个位置（物理像素）。</summary>
    public void SetBounds(int x, int y, int width, int height)
    {
        if (Handle == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return;
        }

        var packedSize = (width & 0xFFFF) | ((height & 0xFFFF) << 16);
        var packedPoint = (x & 0xFFFF) | ((y & 0xFFFF) << 16);
        PostMessage(Handle, WmAppBounds, new IntPtr(packedSize), new IntPtr(packedPoint));
    }

    /// <summary>画面窗口当前是否真的显示着。窗口可能不是我们拉起来的（例如上一次运行留下的），所以不能只看本地字段。</summary>
    public bool IsVisible => Handle != IntPtr.Zero && IsWindowVisible(Handle);

    /// <summary>
    /// 立刻把画面窗口搬到指定位置（同步改窗口，走 PostMessage 会排队，拖动时就跟不上手）。
    /// 拖动控制台期间用这个，收手后再用 SetBounds 做一次精确对齐。
    /// </summary>
    public void MoveNow(int x, int y, int width, int height)
    {
        if (Handle == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return;
        }

        SetWindowPos(Handle, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
    }

    public void SetVisible(bool visible)
    {
        if (Handle == IntPtr.Zero)
        {
            return;
        }

        PostMessage(Handle, WmAppVisible, new IntPtr(visible ? 1 : 0), IntPtr.Zero);
    }

    /// <summary>画中画开关：开着时画面窗口只显示、不收输入，并置顶。</summary>
    public void SetPip(bool enabled)
    {
        if (Handle == IntPtr.Zero)
        {
            return;
        }

        PostMessage(Handle, WmAppPip, new IntPtr(enabled ? 1 : 0), IntPtr.Zero);
    }

    /// <summary>状态层开关 + 位置：bit0 显示、bit1 位置（0 左上 / 1 左下）。</summary>
    public void SetBadge(bool show, bool bottomLeft)
    {
        if (Handle == IntPtr.Zero)
        {
            return;
        }

        PostMessage(Handle, WmAppBadge, new IntPtr((show ? 1 : 0) | (bottomLeft ? 2 : 0)), IntPtr.Zero);
    }

    public void Stop()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 画面进程已经退出就无所谓。
        }

        _process = null;
        Handle = IntPtr.Zero;
    }

    /// <summary>先看控制台自己的目录，再按仓库布局往上找（开发时各自有 bin 目录）。</summary>
    private static string Resolve()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "AgentDesk.Surface.exe");
        if (File.Exists(beside))
        {
            return beside;
        }

        var directory = AppContext.BaseDirectory;
        for (var depth = 0; depth < 6; depth++)
        {
            directory = Path.GetFullPath(Path.Combine(directory, ".."));
            var candidate = Path.Combine(
                directory, "src", "AgentDesk.Surface", "bin", "Release", "net8.0-windows", "AgentDesk.Surface.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return beside;
    }

    private static IntPtr FindWindow(int processId)
    {
        var found = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var owner);
            if (owner == (uint)processId && IsWindowVisible(handle))
            {
                found = handle;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return found;
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumChildProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    private delegate bool EnumChildProc(IntPtr window, IntPtr parameter);
}

/// <summary>画面区在窗口客户区里的像素矩形。</summary>
internal readonly record struct RectInt(int X, int Y, int Width, int Height);

/// <summary>只为了拿到"客户区左上角在屏幕上的位置"这一点点 Win32。</summary>
internal static class ClientArea
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr window, ref Point32 point);

    public static Windows.Foundation.Point Origin(IntPtr window)
    {
        var point = default(Point32);
        ClientToScreen(window, ref point);
        return new Windows.Foundation.Point(point.X, point.Y);
    }
}
