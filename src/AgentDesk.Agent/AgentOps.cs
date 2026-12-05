using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AgentDesk.Agent;

/// <summary>
/// 在子会话内执行的"手和眼"。
/// 因为进程本身就在子会话的窗口站/桌面上，这些 API 天然只作用于子会话，不碰主桌面。
/// </summary>
internal static partial class AgentOps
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

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(WinPoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    private const uint GaRoot = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint
    {
        public int X;
        public int Y;
    }

    private delegate bool EnumWindowProc(IntPtr window, IntPtr parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// 抓整屏（虚拟桌面范围）。<paramref name="maxWidth"/> &gt; 0 时先等比缩小再存，
    /// <paramref name="jpeg"/> 为真时按 JPEG 编码（控制台预览要的是"够快"，不是无损）。
    /// </summary>
    /// <summary>一张抓好的图：文件多大、桌面多大、缩到几分之一。</summary>
    public readonly record struct Shot(string Path, int Width, int Height, int DesktopWidth, int DesktopHeight, double Brightness)
    {
        public double Scale => DesktopWidth <= 0 ? 1 : Width / (double)DesktopWidth;

        /// <summary>给调用方看的一段话，重点是别拿截图坐标去点。</summary>
        public string Describe()
        {
            var head = $"{Path} · 图 {Width}x{Height}，桌面 {DesktopWidth}x{DesktopHeight}";
            var text = Math.Abs(Scale - 1) < 0.001
                ? head + "\n坐标就是桌面像素，图上量多少就传多少。"
                : head + $"（缩放 {Scale:0.##}）"
                         + $"\n坐标用桌面像素：图上的点 ×{DesktopWidth / (double)Width:0.##} 之后才是桌面坐标（命令行 --x/--y，MCP 与 HTTP 就是 x/y）；"
                         + "要原尺寸图就加 --max-width 0（MCP：maxWidth=0，HTTP：{\"maxWidth\":0}）。";

            // 全黑的图不是"没什么可看"，是抓错了或者根本没画面可抓。
            // 阈值压到 4：深色壁纸的正常画面也在 20 以上，纯黑才是真的抓不到。
            if (Brightness < 4)
            {
                text += $"\n注意：这张图几乎全黑（平均亮度 {Brightness:0.#}）。"
                        + "子会话可能还没登录、屏幕已锁定，或桌面正处在安全桌面（UAC）。"
                        + "先 status 看状态，必要时 start 重开会话。";
            }

            return text;
        }
    }

    public static Shot Capture(string path, int maxWidth = 0, bool jpeg = false)
    {
        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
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
        }

        // 缩到一个合适的宽度：控制台最宽也就一千多像素，原尺寸 2560 宽的 PNG 编码太慢。
        var scaled = maxWidth > 0 && width > maxWidth ? Downscale(bitmap, maxWidth) : null;
        var target = scaled ?? bitmap;

        try
        {
            // 预览时会用固定路径反复覆盖，可能撞上读取方持有文件；重试三次足够。
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    if (jpeg)
                    {
                        SaveJpeg(target, path);
                    }
                    else
                    {
                        target.Save(path, ImageFormat.Png);
                    }

                    return new Shot(path, target.Width, target.Height, width, height, AverageBrightness(target));
                }
                catch (Exception) when (attempt < 3)
                {
                    Thread.Sleep(60);
                }
            }

            if (jpeg)
            {
                SaveJpeg(target, path);
            }
            else
            {
                target.Save(path, ImageFormat.Png);
            }

            return new Shot(path, target.Width, target.Height, width, height, AverageBrightness(target));
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    /// <summary>抽样算个平均亮度。只为了分辨"正常画面"和"整片黑"。每 32 像素取一个点，够快。</summary>
    private static double AverageBrightness(Bitmap bitmap)
    {
        var stepX = Math.Max(1, bitmap.Width / 32);
        var stepY = Math.Max(1, bitmap.Height / 18);
        long sum = 0;
        var count = 0;

        for (var y = 0; y < bitmap.Height; y += stepY)
        {
            for (var x = 0; x < bitmap.Width; x += stepX)
            {
                var pixel = bitmap.GetPixel(x, y);
                sum += (pixel.R * 299 + pixel.G * 587 + pixel.B * 114) / 1000;
                count++;
            }
        }

        return count == 0 ? 0 : sum / (double)count;
    }

    /// <summary>子会话桌面的像素范围。</summary>
    private static (int Left, int Top, int Width, int Height) DesktopBounds() =>
        (GetSystemMetrics(SmXVirtualScreen),
         GetSystemMetrics(SmYVirtualScreen),
         Math.Max(1, GetSystemMetrics(SmCxVirtualScreen)),
         Math.Max(1, GetSystemMetrics(SmCyVirtualScreen)));

    /// <summary>
    /// 坐标不在桌面上就直接报错。SendInput 会把越界坐标夹到屏幕边上，
    /// 静默点在别的按钮上，比失败更难查。
    /// </summary>
    private static void EnsureOnDesktop(int x, int y)
    {
        var (left, top, width, height) = DesktopBounds();
        var right = left + width - 1;
        var bottom = top + height - 1;
        if (x < left || x > right || y < top || y > bottom)
        {
            throw new ArgumentException(
                $"坐标 ({x},{y}) 不在子会话桌面内（桌面 {width}x{height}，范围 x {left}..{right} / y {top}..{bottom}）。"
                + "先用 capture 或 uia 确认真实位置；capture 默认把图缩到 1280 宽，它的返回里写着图上的点要乘几。");
        }
    }

    /// <summary>这个点上是什么窗口。点到桌面时说清楚，免得以为点中了目标。</summary>
    private static string DescribeWindowAt(int x, int y)
    {
        var window = WindowFromPoint(new WinPoint { X = x, Y = y });
        if (window == IntPtr.Zero)
        {
            return "没有窗口";
        }

        var root = GetAncestor(window, GaRoot);
        if (root != IntPtr.Zero)
        {
            window = root;
        }

        var className = new System.Text.StringBuilder(256);
        GetClassName(window, className, className.Capacity);
        var title = new System.Text.StringBuilder(512);
        GetWindowText(window, title, title.Capacity);

        var cls = className.ToString();
        if (cls is "Progman" or "WorkerW")
        {
            return "桌面（这个位置没有窗口，可能点空了）";
        }

        var name = title.ToString();
        return name.Length == 0 ? $"「{cls}」(无标题)" : $"「{name}」";
    }

    /// <summary>前台窗口叫什么。前台是桌面（没有焦点窗口）时返回 null——那时候打字落不到任何地方。</summary>
    private static string? DescribeForegroundWindow()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero)
        {
            return null;
        }

        var className = new System.Text.StringBuilder(256);
        GetClassName(window, className, className.Capacity);
        var cls = className.ToString();
        if (cls is "Progman" or "WorkerW")
        {
            return null;
        }

        var title = new System.Text.StringBuilder(512);
        GetWindowText(window, title, title.Capacity);
        var name = title.ToString();
        return name.Length == 0 ? $"「{cls}」(无标题)" : $"「{name}」";
    }

    private static Bitmap Downscale(Bitmap source, int maxWidth)
    {
        var scale = maxWidth / (double)source.Width;
        var targetWidth = Math.Max(1, maxWidth);
        var targetHeight = Math.Max(1, (int)Math.Round(source.Height * scale));

        var target = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(target);
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
        graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighSpeed;
        graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
        graphics.DrawImage(source, 0, 0, targetWidth, targetHeight);
        return target;
    }

    private static void SaveJpeg(Bitmap bitmap, string path)
    {
        var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (codec is null)
        {
            bitmap.Save(path, ImageFormat.Jpeg);
            return;
        }

        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 72L);
        bitmap.Save(path, codec, parameters);
    }

    /// <summary>枚举顶层可见窗口，给出 agent 判断当前界面所需的最小信息。</summary>
    public static JsonElement ListWindows()
    {
        var list = new List<object>();

        // 前台窗口只问一次：每个窗口都问一遍 GetForegroundWindow 纯属白跑。
        // 有了这一列，接管前后对比才能说"焦点从 A 挪到了 B"，而不只是"窗口没动"。
        var foreground = GetForegroundWindow();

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
                foreground = window == foreground,
            });
            return true;
        }, IntPtr.Zero);

        return JsonSerializer.SerializeToElement(list);
    }

    /// <summary>
    /// 枚举 UIA 控件树，给 agent 一份"带名字和矩形"的清单。
    /// <para>
    /// 比整屏截图省得多：一个按钮在这里是 120 字节，在 PNG 里是几十 KB 的像素。
    /// 也只读，不会碰任何控件。
    /// </para>
    /// </summary>
    public static JsonElement DumpUia(int depth, int maxNodes, string? window, bool withValues = false)
    {
        var root = System.Windows.Automation.AutomationElement.RootElement;
        var fallback = false;
        if (!string.IsNullOrWhiteSpace(window))
        {
            var matched = FindTopWindow(window);
            // 找不到就退回整个桌面，但要说明白：不声不响给一整屏控件，调用方会照着点错东西。
            if (matched is null)
            {
                fallback = true;
            }
            else
            {
                root = matched;
            }
        }

        var nodes = new List<object>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        WalkUia(root, 1, Math.Clamp(depth, 1, 12), Math.Clamp(maxNodes, 1, 600), nodes, watch, withValues);

        return JsonSerializer.SerializeToElement(new
        {
            window = SafeUiaName(root),
            requested = string.IsNullOrWhiteSpace(window) ? null : window,
            fallback,
            truncated = nodes.Count >= maxNodes,
            elapsedMs = watch.ElapsedMilliseconds,
            // 表里的 x,y 是桌面像素，跟 click 用的同一套；带出来省得调用方再换算。
            desktopWidth = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen)),
            desktopHeight = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen)),
            nodes,
        });
    }

    private static void WalkUia(System.Windows.Automation.AutomationElement element, int level, int depth,
        int maxNodes, List<object> bag, System.Diagnostics.Stopwatch watch, bool withValues = false)
    {
        if (level > depth || bag.Count >= maxNodes || watch.ElapsedMilliseconds > 3000)
        {
            return;
        }

        var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
        System.Windows.Automation.AutomationElement? child;
        try
        {
            child = walker.GetFirstChild(element);
        }
        catch (Exception)
        {
            return;
        }

        while (child is not null && bag.Count < maxNodes && watch.ElapsedMilliseconds <= 6000)
        {
            var described = DescribeUia(child, withValues);
            if (described is not null)
            {
                bag.Add(described);
            }

            WalkUia(child, level + 1, depth, maxNodes, bag, watch, withValues);

            try
            {
                child = walker.GetNextSibling(child);
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    /// <summary>挑真正有用的信息：名字、类型、自动化 id、类名、屏幕矩形、能不能点。</summary>
    private static object? DescribeUia(System.Windows.Automation.AutomationElement element, bool withValues = false)
    {
        string name;
        string type;
        string automationId;
        string className;
        bool enabled;
        bool offscreen;
        int x, y, width, height;

        try
        {
            var current = element.Current;
            name = Trim(current.Name, 120);
            automationId = current.AutomationId ?? string.Empty;
            className = current.ClassName ?? string.Empty;
            type = (current.ControlType?.ProgrammaticName ?? "ControlType.Custom").Replace("ControlType.", string.Empty);
            enabled = current.IsEnabled;
            offscreen = current.IsOffscreen;
            var bounds = current.BoundingRectangle;
            x = (int)Math.Round(bounds.X);
            y = (int)Math.Round(bounds.Y);
            width = (int)Math.Round(bounds.Width);
            height = (int)Math.Round(bounds.Height);
        }
        catch (Exception)
        {
            // 控件在枚举途中消失是常态（列表重绘、窗口关闭），跳过即可。
            return null;
        }

        var actions = new List<string>();
        try
        {
            if (element.TryGetCurrentPattern(System.Windows.Automation.InvokePattern.Pattern, out _)) actions.Add("invoke");
            if (element.TryGetCurrentPattern(System.Windows.Automation.TogglePattern.Pattern, out _)) actions.Add("toggle");
            if (element.TryGetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern, out _)) actions.Add("select");
            if (element.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out _)) actions.Add("value");
            if (element.TryGetCurrentPattern(System.Windows.Automation.ExpandCollapsePattern.Pattern, out _)) actions.Add("expand");
        }
        catch (Exception)
        {
            // 支持的模式查不出来不算错，只是这份清单少一列。
        }

        // 纯容器、没名字、也不可操作：对 agent 没信息量，别占额度。
        var isNoise = name.Length == 0 && automationId.Length == 0 && actions.Count == 0
                      && (offscreen || type is "Pane" or "Group" or "Custom" or "Unknown");
        if (isNoise)
        {
            return null;
        }

        // 只有接管前后对比（takeover 快照）才读值：多读一个模式要跨进程问一次，
        // 普通枚举每帧都读会把一次 DumpUia 拖慢好几倍。
        string? value = null;
        string? toggle = null;
        if (withValues)
        {
            try
            {
                if (element.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out var valuePattern))
                {
                    value = Trim(((System.Windows.Automation.ValuePattern)valuePattern).Current.Value, 160);
                }
            }
            catch (Exception)
            {
                // 读不到值就当没有，不耽误别的字段。
            }

            try
            {
                if (element.TryGetCurrentPattern(System.Windows.Automation.TogglePattern.Pattern, out var togglePattern))
                {
                    toggle = ((System.Windows.Automation.TogglePattern)togglePattern).Current.ToggleState.ToString();
                }
            }
            catch (Exception)
            {
                // 同上。
            }
        }

        return new
        {
            name,
            type,
            id = automationId,
            @class = className,
            x,
            y,
            width,
            height,
            enabled,
            actions,
            value,
            toggle,
        };
    }

    private static System.Windows.Automation.AutomationElement? FindTopWindow(string title)
    {
        try
        {
            var children = System.Windows.Automation.AutomationElement.RootElement
                .FindAll(System.Windows.Automation.TreeScope.Children,
                    System.Windows.Automation.Condition.TrueCondition);

            foreach (System.Windows.Automation.AutomationElement child in children)
            {
                var name = SafeUiaName(child);
                if (name.Length > 0 && name.Contains(title, StringComparison.OrdinalIgnoreCase))
                {
                    return child;
                }
            }
        }
        catch (Exception)
        {
            // 找不到就退回整个桌面。
        }

        return null;
    }

    private static string SafeUiaName(System.Windows.Automation.AutomationElement element)
    {
        try
        {
            return Trim(element.Current.Name, 120);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string Trim(string? value, int max)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= max ? value : value[..max];
    }

    /// <summary>按命令参数抓一张图，连同尺寸一起返回（给 Program 组 data 用）。</summary>
    public static (bool Ok, string Message, Shot Shot) CaptureShot(JsonElement arguments)
    {
        var path = arguments.TryGetProperty("path", out var pathArg) && pathArg.ValueKind == JsonValueKind.String
            ? pathArg.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = DefaultShotPath();
        }

        var maxWidth = arguments.TryGetProperty("maxWidth", out var widthArg) ? widthArg.GetInt32() : 0;
        var jpeg = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                   || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                   || (arguments.TryGetProperty("format", out var formatArg)
                       && string.Equals(formatArg.GetString(), "jpeg", StringComparison.OrdinalIgnoreCase));

        var shot = Rected(arguments) is { } rect
            ? CaptureRegion(path, maxWidth, jpeg, rect.X, rect.Y, rect.W, rect.H)
            : Capture(path, maxWidth, jpeg);
        return (true, shot.Describe(), shot);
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
                var maxWidth = arguments.TryGetProperty("maxWidth", out var widthArg) ? widthArg.GetInt32() : 0;
                var jpeg = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                           || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                           || (arguments.TryGetProperty("format", out var formatArg)
                               && string.Equals(formatArg.GetString(), "jpeg", StringComparison.OrdinalIgnoreCase));
                return (true, Capture(path, maxWidth, jpeg).Describe());

            case "move":
            {
                var toX = Require(arguments, "x");
                var toY = Require(arguments, "y");
                EnsureOnDesktop(toX, toY);
                NativeInput.MoveTo(toX, toY);
                return (true, $"已移动指针 ({toX},{toY}) → {DescribeWindowAt(toX, toY)}");
            }

            case "click":
            {
                var clickX = Require(arguments, "x");
                var clickY = Require(arguments, "y");
                EnsureOnDesktop(clickX, clickY);
                // 先看清落到哪儿再点：右键会弹出菜单，点完再问就问到菜单上去了。
                var clickTarget = DescribeWindowAt(clickX, clickY);
                var clicks = arguments.TryGetProperty("clicks", out var clicksArg) ? clicksArg.GetInt32() : 1;
                var verifyMs = arguments.TryGetProperty("verifyMs", out var verifyArg) ? verifyArg.GetInt32() : 0;
                var verb = clicks >= 2 ? "双击" : "点击";

                if (verifyMs > 0)
                {
                    // 校验模式：点完盯着画面看一会儿，把"动了/没动"一起回给调用方。
                    var verdict = ClickWithVerify(
                        clickX,
                        clickY,
                        arguments.TryGetProperty("button", out var verifyButton) ? verifyButton.GetString() ?? "left" : "left",
                        clicks,
                        Math.Clamp(verifyMs, 200, 15_000));
                    return (true, $"已{verb} ({clickX},{clickY}) → {clickTarget}" + verdict);
                }

                NativeInput.Click(
                    clickX,
                    clickY,
                    arguments.TryGetProperty("button", out var button) ? button.GetString() ?? "left" : "left",
                    clicks);
                return (true, $"已{verb} ({clickX},{clickY}) → {clickTarget}");
            }

            case "drag":
            {
                var fromX = Require(arguments, "fromX");
                var fromY = Require(arguments, "fromY");
                var toX = Require(arguments, "toX");
                var toY = Require(arguments, "toY");
                EnsureOnDesktop(fromX, fromY);
                EnsureOnDesktop(toX, toY);
                var dragTarget = DescribeWindowAt(fromX, fromY);
                NativeInput.Drag(
                    fromX,
                    fromY,
                    toX,
                    toY,
                    arguments.TryGetProperty("button", out var dragButton) ? dragButton.GetString() ?? "left" : "left",
                    arguments.TryGetProperty("steps", out var steps) ? steps.GetInt32() : 24);
                return (true, $"已拖拽 ({fromX},{fromY}) → ({toX},{toY})，起点落在 {dragTarget}");
            }

            case "wheel":
            {
                var wheelX = Require(arguments, "x");
                var wheelY = Require(arguments, "y");
                EnsureOnDesktop(wheelX, wheelY);
                NativeInput.Wheel(
                    wheelX,
                    wheelY,
                    arguments.TryGetProperty("delta", out var delta) ? delta.GetInt32() : 120);
                return (true, $"已滚动 ({wheelX},{wheelY}) → {DescribeWindowAt(wheelX, wheelY)}");
            }

            case "type":
            {
                var typed = arguments.GetProperty("text").GetString() ?? string.Empty;
                var target = DescribeForegroundWindow();
                NativeInput.TypeText(typed);

                // 打字落在"当前有焦点的那个窗口"上，跟 click 不一样，没法按坐标找落点。
                // 所以回执必须报清楚落到了谁身上：前台是桌面/没窗口时，字其实一个都没进去，
                // 原来这里照回「已输入文本」，agent 以为写进去了，实际白写（验收时踩的就是这个）。
                if (target is null)
                {
                    return (true,
                        $"发了 {typed.Length} 个字符，但前台没有可用窗口（落在桌面上），大概率一个字都没进去。"
                        + "先 window --action activate 把目标窗口切上来，或 click 一下输入框再打字。");
                }

                return (true, $"已输入 {typed.Length} 个字符 → {target}");
            }

            case "key":
                NativeInput.PressCombo(arguments.GetProperty("keys").GetString() ?? throw new ArgumentException("缺少 keys。"));
                return (true, "已发送组合键");

            case "shell":
            {
                var imagePath = arguments.GetProperty("path").GetString() ?? throw new ArgumentException("缺少 path。");
                var commandLine = arguments.TryGetProperty("arguments", out var extra) ? extra.GetString() ?? string.Empty : string.Empty;
                var waitMs = arguments.TryGetProperty("wait", out var waitArg) ? Math.Max(0, waitArg.GetInt32()) : 0;

                // 不用 UseShellExecute：ShellExecuteEx 在子会话里会因找不到交互式 shell 状态报 InvalidOperationException。
                // CreateProcess（UseShellExecute=false）会自行在 PATH 里找 exe，也不需要关联程序。
                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = imagePath,
                    Arguments = commandLine,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                if (waitMs > 0)
                {
                    startInfo.RedirectStandardOutput = true;
                    startInfo.RedirectStandardError = true;
                }

                var process = System.Diagnostics.Process.Start(startInfo)
                              ?? throw new InvalidOperationException("进程没起来。");

                if (waitMs == 0)
                {
                    // 程序起来就退了，说明它没在正常跑。别只回一个 pid 让人以为成功了。
                    if (process.WaitForExit(400))
                    {
                        return process.ExitCode == 0
                            ? (true, $"已启动 {imagePath}（pid={process.Id}），它立刻退出了，退出码 0。"
                                     + "要看它的输出就加 --wait 3000。")
                            : (false, $"已启动 {imagePath}（pid={process.Id}），但它立刻退出，退出码 {process.ExitCode}"
                                      + " —— 路径、参数或权限可能不对。加 --wait 3000 能拿到 stderr。");
                    }

                    return (true, $"已启动 {imagePath}（pid={process.Id}）");
                }

                // 先把读管道挂上，再去等退出：等完再读，遇到输出多的程序会互相卡住。
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                var exited = process.WaitForExit(waitMs);

                if (!exited)
                {
                    return (true, $"{imagePath} 已启动（pid={process.Id}），{waitMs} ms 内没退出");
                }

                var output = new System.Text.StringBuilder();
                var outText = stdout.Wait(1000) ? stdout.Result : string.Empty;
                var errText = stderr.Wait(1000) ? stderr.Result : string.Empty;
                if (outText.Trim().Length > 0)
                {
                    output.Append("stdout: ").Append(Clip(outText.Trim(), 1600));
                }

                if (errText.Trim().Length > 0)
                {
                    if (output.Length > 0) output.Append('\n');
                    output.Append("stderr: ").Append(Clip(errText.Trim(), 1600));
                }

                var head = $"已启动 {imagePath}（pid={process.Id}）退出码 {process.ExitCode}";
                return (true, output.Length == 0 ? head : head + "\n" + output);
            }

            case "clipboard-get":
                return (true, ReadClipboard() ?? string.Empty);
            case "clipboard-set":
            {
                var text = arguments.TryGetProperty("text", out var clipText) ? clipText.GetString() ?? string.Empty : string.Empty;
                WriteClipboard(text);
                return (true, $"已写入剪贴板（{text.Length} 字符）");
            }

            case "uia-click":
            {
                var (ok, message, _) = UiaClick(
                    OptionalString(arguments, "name"),
                    OptionalString(arguments, "automationId"),
                    OptionalString(arguments, "window"),
                    OptionalString(arguments, "type"),
                    arguments.TryGetProperty("index", out var indexArg) ? indexArg.GetInt32() : 0,
                    OptionalString(arguments, "action"));
                return (ok, message);
            }

            case "window":
                return ControlWindow(
                    OptionalString(arguments, "title"),
                    arguments.TryGetProperty("handle", out var handleArg) && handleArg.ValueKind == JsonValueKind.Number
                        ? handleArg.GetInt64()
                        : 0,
                    OptionalString(arguments, "action") ?? "activate",
                    arguments.TryGetProperty("x", out var windowX) ? windowX.GetInt32() : 0,
                    arguments.TryGetProperty("y", out var windowY) ? windowY.GetInt32() : 0,
                    arguments.TryGetProperty("width", out var windowW) ? windowW.GetInt32() : 0,
                    arguments.TryGetProperty("height", out var windowH) ? windowH.GetInt32() : 0);

            case "keep-awake":
            {
                var enabled = !(arguments.TryGetProperty("enabled", out var enabledArg) && enabledArg.ValueKind == JsonValueKind.False);
                var seconds = arguments.TryGetProperty("seconds", out var secondsArg) ? secondsArg.GetInt32() : 0;
                return KeepAwake(enabled, Math.Max(0, seconds));
            }

            default:
                return (false, "未知命令：" + command);
        }
    }

    private static string? OptionalString(JsonElement arguments, string name)
    {
        return arguments.ValueKind == JsonValueKind.Object
               && arguments.TryGetProperty(name, out var value)
               && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int Require(JsonElement arguments, string name)
    {
        return (int)Math.Round(arguments.GetProperty(name).GetDouble());
    }

    private static string Clip(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    // ------------------------------------------------------------ 剪贴板

    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);

    /// <summary>剪贴板同一时刻只允许一个进程持有，被占用时重试几次。</summary>
    private static void WithClipboard(Action action)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(60);
                continue;
            }

            try
            {
                action();
                return;
            }
            finally
            {
                CloseClipboard();
            }
        }

        throw new InvalidOperationException("剪贴板一直被别人占着，没能打开。");
    }

    private static string? ReadClipboard()
    {
        string? text = null;
        WithClipboard(() =>
        {
            if (!IsClipboardFormatAvailable(CfUnicodeText))
            {
                return;
            }

            var handle = GetClipboardData(CfUnicodeText);
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero)
            {
                return;
            }

            try
            {
                text = Marshal.PtrToStringUni(pointer);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        });

        return text;
    }

    private static void WriteClipboard(string text)
    {
        WithClipboard(() =>
        {
            EmptyClipboard();

            var bytes = System.Text.Encoding.Unicode.GetByteCount(text) + 2;
            var handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
            if (handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("分配剪贴板内存失败。");
            }

            var pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero)
            {
                throw new InvalidOperationException("锁定剪贴板内存失败。");
            }

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, pointer, text.Length);
                Marshal.WriteInt16(pointer, text.Length * 2, 0);
            }
            finally
            {
                GlobalUnlock(handle);
            }

            // SetClipboardData 成功后内存归系统所有，不能自己释放。
            if (SetClipboardData(CfUnicodeText, handle) == IntPtr.Zero)
            {
                throw new InvalidOperationException("写剪贴板失败，错误码 " + Marshal.GetLastWin32Error());
            }
        });
    }

    private static string DefaultShotPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk", "shots", $"agent-{DateTime.Now:HHmmss}.png");
}
