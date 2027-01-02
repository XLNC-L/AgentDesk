using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AgentDesk.Desktop;

/// <summary>
/// 窗口的 DPI 档位和它所在的显示器对不上时，DWM 会照常报"可见、置顶、坐标也在屏内"，
/// 却一个像素都不合成——屏幕上什么都看不到，而且同一个 HWND 之后怎么 Show 都不会再画出来。
/// <para>
/// 实测 2026-12-28：主屏 96 DPI（2560×1440），画中画窗口的 GetDpiForWindow 却是 144。
/// 窗口是被创建在了 150% 的竖屏上、之后才摆回主屏，DPI 没跟着改，于是点"画中画"只留下托盘能点。
/// 这里做两件事：给摆位提供准确的主屏工作区，以及判断这种 DPI 不一致好让调用方丢掉重建。
/// </para>
/// </summary>
internal static class DpiGuard
{
    private const int MdtEffective = 0;
    private const uint MonitorDefaultToNearest = 2;
    private const uint MonitorDefaultToPrimary = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect32 Monitor;
        public Rect32 Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    public static IntPtr Handle(Window window)
    {
        try
        {
            return new WindowInteropHelper(window).Handle;
        }
        catch (InvalidOperationException)
        {
            // 窗口还没建 HWND。
            return IntPtr.Zero;
        }
    }

    public static bool OnMonitor(IntPtr hwnd) =>
        hwnd == IntPtr.Zero || MonitorFromWindow(hwnd, 0) != IntPtr.Zero;

    public static uint WindowDpi(IntPtr hwnd) => hwnd == IntPtr.Zero ? 0 : GetDpiForWindow(hwnd);

    public static uint MonitorDpi(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 0;
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return 0;
        return GetDpiForMonitor(monitor, MdtEffective, out var x, out _) == 0 ? x : 0;
    }

    /// <summary>取不到（返回 0）时按"一致"算，别因为读不到就反复重建。</summary>
    public static bool Matches(IntPtr hwnd)
    {
        var window = WindowDpi(hwnd);
        var monitor = MonitorDpi(hwnd);
        return DpiPolicy.Matches(window, monitor);
    }

    public static string Describe(IntPtr hwnd) =>
        $"窗口 {WindowDpi(hwnd)} / 屏幕 {MonitorDpi(hwnd)}";

    /// <summary>
    /// 主屏工作区，换成 DIP。不用 <see cref="SystemParameters.WorkArea"/>：
    /// 多屏混合 DPI 时它按"系统 DPI"换算，算出来的位置可能落到竖屏上，
    /// 窗口就会被创建成竖屏的 DPI 档位（150%），再摆回主屏后 DWM 不再合成。
    /// </summary>
    public static Rect PrimaryWorkAreaDip()
    {
        var monitor = MonitorFromWindow(IntPtr.Zero, MonitorDefaultToPrimary);
        if (monitor == IntPtr.Zero) return SystemParameters.WorkArea;

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return SystemParameters.WorkArea;

        var dpi = GetDpiForMonitor(monitor, MdtEffective, out var x, out _) == 0 ? x : 96;
        var scale = DpiPolicy.ToDipScale(dpi);
        return new Rect(
            info.Work.Left * scale,
            info.Work.Top * scale,
            (info.Work.Right - info.Work.Left) * scale,
            (info.Work.Bottom - info.Work.Top) * scale);
    }
}
