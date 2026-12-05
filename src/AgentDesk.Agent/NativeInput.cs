using System.Runtime.InteropServices;

namespace AgentDesk.Agent;

/// <summary>
/// 输入注入。全部走 <c>SendInput</c>：在子会话内调用时只作用于子会话，
/// 主桌面的鼠标键盘不受影响。
/// </summary>
internal static class NativeInput
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseVirtualDesk = 0x4000;
    private const uint MouseAbsolute = 0x8000;
    private const uint MouseWheel = 0x0800;

    private const uint KeyUp = 0x0002;
    private const uint KeyUnicode = 0x0004;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;

        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScan(char ch);

    private static readonly Dictionary<string, ushort> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11,
        ["control"] = 0x11,
        ["alt"] = 0x12,
        ["shift"] = 0x10,
        ["win"] = 0x5B,
        ["lwin"] = 0x5B,
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["tab"] = 0x09,
        ["esc"] = 0x1B,
        ["escape"] = 0x1B,
        ["space"] = 0x20,
        ["backspace"] = 0x08,
        ["delete"] = 0x2E,
        ["del"] = 0x2E,
        ["insert"] = 0x2D,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pageup"] = 0x21,
        ["pagedown"] = 0x22,
        ["up"] = 0x26,
        ["down"] = 0x28,
        ["left"] = 0x25,
        ["right"] = 0x27,
        ["f1"] = 0x70,
        ["f2"] = 0x71,
        ["f3"] = 0x72,
        ["f4"] = 0x73,
        ["f5"] = 0x74,
        ["f6"] = 0x75,
        ["f7"] = 0x76,
        ["f8"] = 0x77,
        ["f9"] = 0x78,
        ["f10"] = 0x79,
        ["f11"] = 0x7A,
        ["f12"] = 0x7B,
    };

    /// <summary>把屏幕坐标换算成 SendInput 需要的虚拟桌面归一化坐标（0..65535）。</summary>
    private static (int left, int top, int width, int height) VirtualScreen()
    {
        return (
            GetSystemMetrics(SmXVirtualScreen),
            GetSystemMetrics(SmYVirtualScreen),
            Math.Max(1, GetSystemMetrics(SmCxVirtualScreen)),
            Math.Max(1, GetSystemMetrics(SmCyVirtualScreen)));
    }

    private static (int dx, int dy) Normalize(int x, int y)
    {
        var (left, top, width, height) = VirtualScreen();
        var dx = (int)Math.Round((x - left) * 65535.0 / Math.Max(1, width - 1));
        var dy = (int)Math.Round((y - top) * 65535.0 / Math.Max(1, height - 1));
        return (Math.Clamp(dx, 0, 65535), Math.Clamp(dy, 0, 65535));
    }

    private static void Send(Input[] inputs)
    {
        if (inputs.Length == 0)
        {
            return;
        }

        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent != inputs.Length)
        {
            throw new InvalidOperationException(
                $"SendInput 只发送了 {sent}/{inputs.Length} 个事件（错误码 {Marshal.GetLastWin32Error()}）。");
        }
    }

    private static Input MouseEvent(uint flags, int x = 0, int y = 0)
    {
        var input = new Input { Type = InputMouse };
        input.Union.Mouse.Flags = flags;
        input.Union.Mouse.Dx = x;
        input.Union.Mouse.Dy = y;
        return input;
    }

    private static Input KeyEvent(ushort virtualKey, bool up, ushort scanCode = 0, uint extraFlags = 0)
    {
        var input = new Input { Type = InputKeyboard };
        input.Union.Keyboard.VirtualKey = virtualKey;
        input.Union.Keyboard.ScanCode = scanCode;
        input.Union.Keyboard.Flags = (up ? KeyUp : 0) | extraFlags;
        return input;
    }

    /// <summary>把指针移到屏幕绝对坐标。</summary>
    public static void MoveTo(int x, int y)
    {
        var (dx, dy) = Normalize(x, y);
        Send(new[] { MouseEvent(MouseMove | MouseAbsolute | MouseVirtualDesk, dx, dy) });
        PointerOverlay.Mark(x, y, click: false);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(WinPoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, [MarshalAs(UnmanagedType.Bool)] bool doAttach);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// 点之前先把窗口顶到前台。Windows 有条老规矩：后台窗口被点一下，这一下常常只用来
    /// "激活窗口"、不转给控件——表现就是点菜单要点两次。这里先自己激活，睡一小会儿再去点。
    /// 返回 true 表示点下去时那个窗口确实在前台（本来就在也算）。
    /// </summary>
    public static bool EnsureForegroundAt(int x, int y)
    {
        try
        {
            var window = GetAncestor(WindowFromPoint(new WinPoint { X = x, Y = y }), 2);
            if (window == IntPtr.Zero || GetForegroundWindow() == window)
            {
                return true;
            }

            // 前台窗口属于别的线程时，系统会拒绝我们抢焦点；临时把自己的输入队列挂过去就能过。
            var foreground = GetForegroundWindow();
            var foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, IntPtr.Zero);
            var targetThread = GetWindowThreadProcessId(window, IntPtr.Zero);
            var attached = foregroundThread != 0
                           && targetThread != 0
                           && foregroundThread != targetThread
                           && AttachThreadInput(targetThread, foregroundThread, true);

            try
            {
                BringWindowToTop(window);
                SetForegroundWindow(window);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(targetThread, foregroundThread, false);
                }
            }

            // 前台切换有个过渡，立刻发点击会被吞掉。
            Thread.Sleep(120);
            return GetForegroundWindow() == window;
        }
        catch (Exception)
        {
            // 焦点这种锦上添花的事，失败了也别把点击本身拖下水。
            return false;
        }
    }

    /// <summary>在指定坐标点击。<paramref name="clicks"/> 为 2 时是双击（中间停 70 ms，双击间隔上限内）。</summary>
    public static void Click(int x, int y, string button, int clicks = 1)
    {
        EnsureForegroundAt(x, y);
        PointerOverlay.Mark(x, y, click: true);
        var (dx, dy) = Normalize(x, y);
        var down = button switch
        {
            "right" => MouseRightDown,
            "middle" => MouseMiddleDown,
            _ => MouseLeftDown,
        };
        var up = button switch
        {
            "right" => MouseRightUp,
            "middle" => MouseMiddleUp,
            _ => MouseLeftUp,
        };

        var events = new List<Input> { MouseEvent(MouseMove | MouseAbsolute | MouseVirtualDesk, dx, dy) };
        for (var i = 0; i < Math.Clamp(clicks, 1, 3); i++)
        {
            events.Add(MouseEvent(down));
            events.Add(MouseEvent(up));
            if (i == 0)
            {
                // 两次按下之间必须留一点间隙，否则系统会当成一次长按而不是双击。
                Send(events.ToArray());
                events.Clear();
                Thread.Sleep(70);
            }
        }

        Send(events.ToArray());
    }

    /// <summary>
    /// 从一点拖到另一点：按下 → 分步移动（中间要发几次移动事件，
    /// 一步到位很多程序识别不出拖拽）→ 抬起。
    /// </summary>
    public static void Drag(int fromX, int fromY, int toX, int toY, string button, int steps)
    {
        EnsureForegroundAt(fromX, fromY);
        PointerOverlay.Mark(fromX, fromY, click: true);
        var (startX, startY) = Normalize(fromX, fromY);
        var (endDx, endDy) = Normalize(toX, toY);

        var down = button switch
        {
            "right" => MouseRightDown,
            "middle" => MouseMiddleDown,
            _ => MouseLeftDown,
        };
        var up = button switch
        {
            "right" => MouseRightUp,
            "middle" => MouseMiddleUp,
            _ => MouseLeftUp,
        };

        Send(new[]
        {
            MouseEvent(MouseMove | MouseAbsolute | MouseVirtualDesk, startX, startY),
            MouseEvent(down),
        });
        Thread.Sleep(60);

        var count = Math.Clamp(steps, 4, 60);
        var (startDx, startDy) = Normalize(fromX, fromY);
        for (var i = 1; i <= count; i++)
        {
            var dx = startDx + (int)Math.Round((endDx - startDx) * (i / (double)count));
            var dy = startDy + (int)Math.Round((endDy - startDy) * (i / (double)count));
            Send(new[] { MouseEvent(MouseMove | MouseAbsolute | MouseVirtualDesk, dx, dy) });

            // 隔几步挪一次指示圈：让"正在往哪拖"看得见，又不至于每 12 ms 重画一次。
            if (i % 3 == 0 || i == count)
            {
                PointerOverlay.Mark(
                    (int)Math.Round(fromX + (toX - fromX) * (i / (double)count)),
                    (int)Math.Round(fromY + (toY - fromY) * (i / (double)count)),
                    click: false);
            }

            Thread.Sleep(12);
        }

        Thread.Sleep(60);
        Send(new[] { MouseEvent(up) });
    }

    /// <summary>在指定坐标滚轮。<paramref name="delta"/> 正数向上滚、负数向下滚，一格 120。</summary>
    public static void Wheel(int x, int y, int delta)
    {
        PointerOverlay.Mark(x, y, click: true);
        var (dx, dy) = Normalize(x, y);
        var wheel = MouseEvent(MouseMove | MouseAbsolute | MouseVirtualDesk, dx, dy);
        wheel.Union.Mouse.Flags |= MouseWheel;
        wheel.Union.Mouse.MouseData = unchecked((uint)delta);
        Send(new[] { wheel });
    }

    /// <summary>按 Unicode 直接输入文本，绕开输入法。</summary>
    public static void TypeText(string text)
    {
        var events = new List<Input>(text.Length * 2);
        foreach (var ch in text)
        {
            var scan = (ushort)ch;
            events.Add(KeyEvent(0, false, scan, KeyUnicode));
            events.Add(KeyEvent(0, true, scan, KeyUnicode));
        }

        // 一次发太多会超过 SendInput 的批量上限，按 200 个事件分批。
        for (var i = 0; i < events.Count; i += 200)
        {
            Send(events.Skip(i).Take(200).ToArray());
            Thread.Sleep(10);
        }
    }

    /// <summary>按组合键，例如 <c>Ctrl+Shift+S</c>。</summary>
    public static void PressCombo(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new ArgumentException("组合键为空。");
        }

        var modifiers = new List<ushort>();
        var key = parts[^1];

        for (var i = 0; i < parts.Length - 1; i++)
        {
            modifiers.Add(ResolveVirtualKey(parts[i]));
        }

        var events = new List<Input>();
        foreach (var modifier in modifiers)
        {
            events.Add(KeyEvent(modifier, up: false));
        }

        var virtualKey = ResolveVirtualKey(key);
        events.Add(KeyEvent(virtualKey, up: false));
        events.Add(KeyEvent(virtualKey, up: true));

        foreach (var modifier in modifiers)
        {
            events.Add(KeyEvent(modifier, up: true));
        }

        Send(events.ToArray());
    }

    private static ushort ResolveVirtualKey(string token)
    {
        if (NamedKeys.TryGetValue(token, out var named))
        {
            return named;
        }

        if (token.Length == 1)
        {
            var ch = token[0];
            var scan = VkKeyScan(ch);
            if (scan >= 0)
            {
                return (ushort)(scan & 0xFF);
            }

            var upper = char.ToUpperInvariant(ch);
            return (ushort)upper;
        }

        throw new ArgumentException("无法识别的键名：" + token);
    }
}
