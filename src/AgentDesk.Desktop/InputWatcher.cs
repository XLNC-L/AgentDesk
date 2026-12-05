using System.Runtime.InteropServices;

namespace AgentDesk.Desktop;

/// <summary>
/// 盯着本机键鼠：人一旦把输入打在预览画面上，就通知外面"他接手了"。
/// <para>
/// 用低层钩子而不是轮询 <c>GetLastInputInfo</c>：后者只知道"有人在动"，分不清动的是
/// 预览画面还是别的窗口；钩子带回坐标，能判断输入是不是落在画面矩形里。
/// agent 的注入走的是子会话那条链路，在本会话的钩子里根本收不到，不会自己触发自己。
/// </para>
/// <para>
/// 回调在输入线程上执行，只做两个判断然后把活甩给 UI 线程，绝不能在这里等 IPC。
/// </para>
/// </summary>
internal sealed class InputWatcher : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;

    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const int WmMouseWheel = 0x020A;
    private const int WmXButtonDown = 0x020B;

    private readonly Func<System.Drawing.Rectangle?> _area;
    private readonly Func<IntPtr> _surfaceHandle;
    private readonly Func<bool> _keyboardAllowed;
    private readonly Action _onHumanInput;
    private readonly HookProc _mouseProc;
    private readonly HookProc _keyboardProc;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private bool _disposed;

    /// <param name="area">预览画面在屏幕上的矩形；返回 null 表示现在没画面可操作。</param>
    /// <param name="surfaceHandle">预览画面的宿主窗口（mstscax 那层）。用来把"点在画面上"和"点在控制台自己的按钮/抽屉上"分开。</param>
    /// <param name="onHumanInput">检测到人在画面上动手时调用（可能很频繁，调用方自己节流）。</param>
    /// <param name="keyboardAllowed">
    /// 键盘要不要算：设置抽屉开着、焦点在里面的输入框时，光标可能恰好停在画面上，
    /// 这时敲字是在改设置，不是在操作子会话。返回 false 就不算。
    /// </param>
    public InputWatcher(
        Func<System.Drawing.Rectangle?> area,
        Func<IntPtr> surfaceHandle,
        Action onHumanInput,
        Func<bool>? keyboardAllowed = null)
    {
        _area = area;
        _surfaceHandle = surfaceHandle;
        _onHumanInput = onHumanInput;
        _keyboardAllowed = keyboardAllowed ?? (() => true);
        _mouseProc = OnMouse;
        _keyboardProc = OnKeyboard;
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, IntPtr.Zero, 0);
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, IntPtr.Zero, 0);

        if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
        {
            // 装不上就算了：没有自动接管，手动 takeover 和按钮都还在。
            App.Log($"输入钩子没装上（鼠标 {_mouseHook}，键盘 {_keyboardHook}），自动接管不可用");
        }
    }

    public bool Active => _mouseHook != IntPtr.Zero || _keyboardHook != IntPtr.Zero;

    /// <summary>
    /// 这一点是不是真打在预览画面上。
    /// <para>
    /// 只判矩形不够：设置抽屉、环境检查面板、弹窗都浮在画面之上，点它们的坐标照样落在
    /// 画面矩形里，于是"人只是点了一下设置"也被当成接管画面——正好是误触最多的那一类。
    /// 再问一次 WindowFromPoint：点在画面上时命中的是 mstscax 那层宿主窗口（或它的子窗口），
    /// 点在 WPF 自己的控件上时命中的是主窗口/Popup 的窗口，两者很好分。
    /// </para>
    /// </summary>
    private bool IsOnSurface(int x, int y)
    {
        var rect = _area();
        if (rect is null || !rect.Value.Contains(x, y))
        {
            return false;
        }

        var host = _surfaceHandle();
        if (host == IntPtr.Zero)
        {
            return false;
        }

        var hit = WindowFromPoint(new NativePoint { X = x, Y = y });
        if (hit == IntPtr.Zero)
        {
            // 问不出来就退回矩形判断：宁可多接管一次，也别让人点了画面没反应。
            return true;
        }

        return hit == host || IsChild(host, hit);
    }

    private IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && !_disposed && wParam.ToInt32() is WmLButtonDown or WmRButtonDown or WmMButtonDown
                    or WmXButtonDown or WmMouseWheel)
            {
                var data = Marshal.PtrToStructure<MouseHookStruct>(lParam);
                if (IsOnSurface(data.Point.X, data.Point.Y))
                {
                    _onHumanInput();
                }
            }
        }
        catch (Exception)
        {
            // 钩子里抛异常会把整条输入链断掉，宁可吞掉。
        }

        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private IntPtr OnKeyboard(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            // 键盘消息不告诉你"往哪个窗口打"，看光标位置来定性：
            // 人用键盘操作画面时，光标一般都还停在画面上。
            if (code >= 0 && !_disposed && wParam.ToInt32() is WmKeyDown or WmSysKeyDown)
            {
                if (_keyboardAllowed() && GetCursorPos(out var point) && IsOnSurface(point.X, point.Y))
                {
                    _onHumanInput();
                }
            }
        }
        catch (Exception)
        {
            // 同上。
        }

        return CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    public void Dispose()
    {
        _disposed = true;
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookStruct
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);
}
