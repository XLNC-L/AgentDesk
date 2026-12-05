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
    private readonly Action _onHumanInput;
    private readonly HookProc _mouseProc;
    private readonly HookProc _keyboardProc;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private bool _disposed;

    /// <param name="area">预览画面在屏幕上的矩形；返回 null 表示现在没画面可操作。</param>
    /// <param name="onHumanInput">检测到人在画面上动手时调用（可能很频繁，调用方自己节流）。</param>
    public InputWatcher(Func<System.Drawing.Rectangle?> area, Action onHumanInput)
    {
        _area = area;
        _onHumanInput = onHumanInput;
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

    private IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && !_disposed && wParam.ToInt32() is WmLButtonDown or WmRButtonDown or WmMButtonDown
                    or WmXButtonDown or WmMouseWheel)
            {
                var data = Marshal.PtrToStructure<MouseHookStruct>(lParam);
                if (_area() is { } rect && rect.Contains(data.Point.X, data.Point.Y))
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
                if (_area() is { } rect && GetCursorPos(out var point) && rect.Contains(point.X, point.Y))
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
}
