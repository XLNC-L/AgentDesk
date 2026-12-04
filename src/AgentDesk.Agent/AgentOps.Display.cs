using System.Runtime.InteropServices;

namespace AgentDesk.Agent;

/// <summary>
/// 子会话的显示模式：读当前分辨率、改分辨率、改回启动时的值。
/// <para>
/// 缩放（DPI）不在这里改：系统缩放要写 <c>HKCU\Control Panel\Desktop\LogPixels</c> 再注销才生效，
/// 做不成"改完立刻看效果"，所以只读不写，改缩放的老老实实去「设置 → 显示」。
/// </para>
/// </summary>
internal static partial class AgentOps
{
    private const int EnumCurrentSettings = -1;
    private const uint CdsUpdateRegistry = 0x00000001;
    private const uint CdsTest = 0x00000002;
    private const uint DmBitsPerPel = 0x00040000;
    private const uint DmPelsWidth = 0x00080000;
    private const uint DmPelsHeight = 0x00100000;
    private const uint DmDisplayFrequency = 0x00400000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        public ushort SpecVersion;
        public ushort DriverVersion;
        public ushort Size;
        public ushort DriverExtra;
        public uint Fields;
        public int PositionX;
        public int PositionY;
        public uint DisplayOrientation;
        public uint DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FormName;

        public ushort LogPixels;
        public uint BitsPerPel;
        public uint PelsWidth;
        public uint PelsHeight;
        public uint DisplayFlags;
        public uint DisplayFrequency;
        public uint IcmMethod;
        public uint IcmIntent;
        public uint MediaType;
        public uint DitherType;
        public uint Reserved1;
        public uint Reserved2;
        public uint PanningWidth;
        public uint PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string? deviceName, int modeNum, ref DevMode devMode, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? deviceName, ref DevMode devMode, IntPtr hwnd, uint flags, IntPtr param);

    private static readonly object DisplayGate = new();
    private static (uint Width, uint Height, uint Bits, uint Hz) _initialDisplay;
    private static bool _initialDisplayKnown;

    /// <summary>读当前显示模式，并顺手记下"第一次看到的样子"，留给 <c>display --reset</c>。</summary>
    public static (bool Ok, string Message, object? Data) DisplayInfo()
    {
        lock (DisplayGate)
        {
            if (!TryRead(out var mode))
            {
                return (false, "读不到当前显示模式（EnumDisplaySettingsEx 失败）。", null);
            }

            RememberInitial(mode);
            return (true, DescribeCurrent(mode), DescribeMode(mode));
        }
    }

    /// <summary>改分辨率。只传要改的项，没传的保持原样；改完回读实际生效值。</summary>
    public static (bool Ok, string Message, object? Data) SetDisplay(uint width, uint height, uint bits, uint hz)
    {
        lock (DisplayGate)
        {
            if (!TryRead(out var mode))
            {
                return (false, "读不到当前显示模式，没法改。", null);
            }

            RememberInitial(mode);

            if (width == 0 && height == 0 && bits == 0 && hz == 0)
            {
                return (false, "没说改成什么：--width / --height / --bits / --hz 至少给一个。读当前值不用带参数。", null);
            }

            var wantedWidth = width == 0 ? mode.PelsWidth : width;
            var wantedHeight = height == 0 ? mode.PelsHeight : height;
            var wantedBits = bits == 0 ? mode.BitsPerPel : bits;
            var wantedHz = hz == 0 ? mode.DisplayFrequency : hz;

            // 已经是这个规格就别再 CDS 一遍：提交成功也只是把注册表里的默认模式重写一次，
            // 而子会话的显示其实是 RDP 虚拟屏，回读还是原样，白白制造"假成功"。
            if (wantedWidth == mode.PelsWidth && wantedHeight == mode.PelsHeight
                && wantedBits == mode.BitsPerPel && wantedHz == mode.DisplayFrequency)
            {
                return (true, $"已经是 {mode.PelsWidth}×{mode.PelsHeight} @ {mode.DisplayFrequency}Hz，不用改。", DescribeMode(mode));
            }

            mode.PelsWidth = wantedWidth;
            mode.PelsHeight = wantedHeight;
            mode.BitsPerPel = wantedBits;
            mode.DisplayFrequency = wantedHz;
            mode.Fields = DmPelsWidth | DmPelsHeight | DmBitsPerPel | DmDisplayFrequency;

            var test = ChangeDisplaySettingsEx(null, ref mode, IntPtr.Zero, CdsTest, IntPtr.Zero);
            if (test != 0)
            {
                return (false, $"{wantedWidth}×{wantedHeight} @ {wantedHz}Hz 这个模式系统不认（{ChangeText(test)}）。"
                               + $"本会话能用的模式：{AvailableModes()}。", null);
            }

            var result = ChangeDisplaySettingsEx(null, ref mode, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero);
            if (result != 0)
            {
                return (false, $"系统接受了这个模式但切换失败（{ChangeText(result)}）。画面可能没变，用 display 再读一次确认。", null);
            }

            if (!TryRead(out var now))
            {
                return (true, $"已切到 {wantedWidth}×{wantedHeight}，但回读失败，没法确认实际值。", null);
            }

            var ok = now.PelsWidth == wantedWidth && now.PelsHeight == wantedHeight;
            if (!ok)
            {
                // 到这儿说明 CDS 报了成功、实际没变。子会话的显示是 RDP 虚拟屏，
                // 尺寸在客户端建立连接时就定死了，会话内再怎么 CDS 都只是被静默忽略。
                return (false,
                    $"要求 {wantedWidth}×{wantedHeight}，实际还是 {now.PelsWidth}×{now.PelsHeight}："
                    + $"这个子会话是 RDP 虚拟屏，只有 {AvailableModes()}，会话内改不动。"
                    + "要换尺寸只能重建子会话（改分辨率会让两个 explorer 的图标缓存对刷，见 docs/limitations.md 第 1 条）。",
                    DescribeMode(now));
            }

            return (true, $"已切到 {now.PelsWidth}×{now.PelsHeight} @ {now.DisplayFrequency}Hz", DescribeMode(now));
        }
    }

    /// <summary>改回 Agent 第一次看到的分辨率。</summary>
    public static (bool Ok, string Message, object? Data) ResetDisplay()
    {
        lock (DisplayGate)
        {
            if (!_initialDisplayKnown)
            {
                return (false, "还没记下启动时的分辨率（先跑一次 display 读一下，或者直接给 --width --height）。", null);
            }

            var (width, height, bits, hz) = _initialDisplay;
            if (!TryRead(out var now))
            {
                return (false, "读不到当前显示模式，没法恢复。", null);
            }

            if (now.PelsWidth == width && now.PelsHeight == height)
            {
                return (true, $"已经是启动时的 {width}×{height}，不用改。", DescribeMode(now));
            }

            return SetDisplay(width, height, bits, hz);
        }
    }

    private static void RememberInitial(DevMode mode)
    {
        if (_initialDisplayKnown)
        {
            return;
        }

        _initialDisplay = (mode.PelsWidth, mode.PelsHeight, mode.BitsPerPel, mode.DisplayFrequency);
        _initialDisplayKnown = true;
    }

    private static bool TryRead(out DevMode mode)
    {
        mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettingsEx(null, EnumCurrentSettings, ref mode, 0);
    }

    /// <summary>这个会话的显示适配器到底给了哪些模式。子会话里通常只有一个，改不动的证据就在这。</summary>
    private static string AvailableModes()
    {
        var seen = new List<string>();
        for (var i = 0; i < 64; i++)
        {
            var probe = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
            if (!EnumDisplaySettingsEx(null, i, ref probe, 0))
            {
                break;
            }

            var text = $"{probe.PelsWidth}×{probe.PelsHeight}@{probe.DisplayFrequency}Hz";
            if (!seen.Contains(text))
            {
                seen.Add(text);
            }
        }

        return seen.Count == 0 ? "一个都枚举不到" : string.Join(" / ", seen.Take(8));
    }

    private static string DescribeCurrent(DevMode mode)
    {
        var percent = mode.LogPixels == 0 ? 100 : mode.LogPixels * 100 / 96;
        return $"当前 {mode.PelsWidth}×{mode.PelsHeight} @ {mode.DisplayFrequency}Hz，{mode.BitsPerPel} 位色，缩放 {percent}%";
    }

    private static object DescribeMode(DevMode mode) => new
    {
        width = mode.PelsWidth,
        height = mode.PelsHeight,
        bitsPerPel = mode.BitsPerPel,
        refreshHz = mode.DisplayFrequency,
        logPixels = mode.LogPixels,
        scalePercent = mode.LogPixels == 0 ? 100 : mode.LogPixels * 100 / 96,
        initialWidth = _initialDisplayKnown ? _initialDisplay.Width : 0,
        initialHeight = _initialDisplayKnown ? _initialDisplay.Height : 0,
    };

    private static string ChangeText(int code) => code switch
    {
        0 => "成功",
        1 => "要重启才生效",
        -1 => "驱动拒绝",
        -2 => "模式不合法",
        -3 => "没写进注册表",
        -4 => "标志位不合法",
        -5 => "参数不合法",
        -6 => "双屏组合不合法",
        _ => $"错误码 {code}",
    };
}
