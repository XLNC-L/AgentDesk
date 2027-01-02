using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace AgentDesk.Agent;

/// <summary>
/// agent 专用的"更稳的手"：点完会核对画面、按控件名字点、等元素出现、
/// 只截一块、在图上标注可点元素、管窗口、按住不休眠。
/// <para>
/// 和 AgentOps.cs 里的基础动作放在一起，但分成两个文件方便读：
/// 那个文件是"手和眼"，这个是"点得准、看得清"。
/// </para>
/// </summary>
internal static partial class AgentOps
{
    // ------------------------------------------------------------ 画面签名 / 点击校验

    private const int SigColumns = 64;
    private const int SigRows = 36;

    /// <summary>整屏缩到 64×36 的灰度指纹。只用来判断"画面动没动"，不做任何精确比较。</summary>
    private static byte[] Signature()
    {
        var (left, top, width, height) = DesktopBounds();
        using var full = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(full))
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

        using var small = new Bitmap(SigColumns, SigRows, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(small))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            graphics.DrawImage(full, 0, 0, SigColumns, SigRows);
        }

        var cells = new byte[SigColumns * SigRows];
        for (var y = 0; y < SigRows; y++)
        {
            for (var x = 0; x < SigColumns; x++)
            {
                var pixel = small.GetPixel(x, y);
                cells[y * SigColumns + x] = (byte)((pixel.R * 299 + pixel.G * 587 + pixel.B * 114) / 1000);
            }
        }

        return cells;
    }

    /// <summary>两帧之间"变了多少"：返回变化格子的比例（0~1）和平均灰度差。</summary>
    private static (double Ratio, double Delta) Compare(byte[] before, byte[] after)
    {
        if (before.Length != after.Length || before.Length == 0)
        {
            return (1, 255);
        }

        var changed = 0;
        long diff = 0;
        for (var index = 0; index < before.Length; index++)
        {
            var value = Math.Abs(before[index] - after[index]);
            diff += value;
            if (value >= 8)
            {
                changed++;
            }
        }

        return (changed / (double)before.Length, diff / (double)before.Length);
    }

    /// <summary>
    /// 点完核对画面：先记指纹，点，然后在 <paramref name="timeoutMs"/> 内看画面动没动。
    /// 返回给调用方的说明里带上"动了/没动"和花了多久 —— 没动通常意味着没点中、
    /// 被别的窗口挡住、或者那个按钮本来就是灰的。
    /// </summary>
    public static string ClickWithVerify(int x, int y, string button, int clicks, int timeoutMs)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        byte[]? before = null;
        try
        {
            before = Signature();
        }
        catch (Exception)
        {
            // 抓不到画面就只点击，别因为校验把点击本身也搞失败。
        }

        NativeInput.Click(x, y, button, clicks);

        if (before is null || timeoutMs <= 0)
        {
            return string.Empty;
        }

        var (ratio, delta) = (0d, 0d);
        while (watch.ElapsedMilliseconds < timeoutMs + 2000)
        {
            Thread.Sleep(120);
            try
            {
                (ratio, delta) = Compare(before, Signature());
            }
            catch (Exception)
            {
                return string.Empty;
            }

            // 一个按钮按下/弹起、一个菜单弹出，变化都在 1% 以上；只动鼠标不会改画面。
            if (ratio >= 0.01 || delta >= 3)
            {
                return $"\n校验：画面在 {Math.Min(watch.ElapsedMilliseconds, timeoutMs)} ms 内变了"
                       + $"（{ratio * 100:0.#}% 的格子），点击生效了。";
            }

            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                break;
            }
        }

        return $"\n校验：点了以后 {timeoutMs} ms 内画面没动（变化 {ratio * 100:0.##}%）。"
               + "可能没点中目标、被别的窗口挡住、按钮是灰的，或者这个操作本来就不改画面"
               + "（比如输入框里打字）。先 capture 看一眼再决定下一步。";
    }

    // ------------------------------------------------------------ 截图：只截一块 / 标注

    /// <summary>只截桌面上一块矩形。<paramref name="x"/>/<paramref name="y"/> 是桌面像素。</summary>
    public static Shot CaptureRegion(string path, int maxWidth, bool jpeg, int x, int y, int width, int height)
    {
        var (left, top, desktopWidth, desktopHeight) = DesktopBounds();
        var right = left + desktopWidth;
        var bottom = top + desktopHeight;

        // 越界的部分裁掉，而不是报错：调用方常常给一个"大概在这儿"的框。
        var clipLeft = Math.Max(left, x);
        var clipTop = Math.Max(top, y);
        var clipRight = Math.Min(right, x + Math.Max(1, width));
        var clipBottom = Math.Min(bottom, y + Math.Max(1, height));
        if (clipRight <= clipLeft || clipBottom <= clipTop)
        {
            throw new ArgumentException($"矩形 ({x},{y},{width},{height}) 完全在桌面 {desktopWidth}×{desktopHeight} 之外。");
        }

        var clipWidth = clipRight - clipLeft;
        var clipHeight = clipBottom - clipTop;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var bitmap = new Bitmap(clipWidth, clipHeight, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var destination = graphics.GetHdc();
            var source = GetDC(IntPtr.Zero);
            try
            {
                if (!BitBlt(destination, 0, 0, clipWidth, clipHeight, source, clipLeft, clipTop, SrcCopy | CaptureBlt))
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

        var scaled = maxWidth > 0 && clipWidth > maxWidth ? Downscale(bitmap, maxWidth) : null;
        var target = scaled ?? bitmap;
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

            return new Shot(path, target.Width, target.Height, clipWidth, clipHeight, AverageBrightness(target));
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    /// <summary>候选元素：有名字或 id，而且真的能操作。太小的、屏外的不要。</summary>
    private static bool IsActionable(AutomationElement element, out string name, out string type, out string id,
        out int x, out int y, out int width, out int height, out List<string> actions)
    {
        name = string.Empty;
        type = string.Empty;
        id = string.Empty;
        x = y = width = height = 0;
        actions = new List<string>();

        try
        {
            var current = element.Current;
            name = Trim(current.Name, 60);
            id = current.AutomationId ?? string.Empty;
            type = (current.ControlType?.ProgrammaticName ?? "ControlType.Custom").Replace("ControlType.", string.Empty);
            if (!current.IsEnabled || current.IsOffscreen)
            {
                return false;
            }

            var bounds = current.BoundingRectangle;
            x = (int)Math.Round(bounds.X);
            y = (int)Math.Round(bounds.Y);
            width = (int)Math.Round(bounds.Width);
            height = (int)Math.Round(bounds.Height);

            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out _)) actions.Add("invoke");
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out _)) actions.Add("toggle");
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _)) actions.Add("select");
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out _)) actions.Add("value");
            if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _)) actions.Add("expand");
        }
        catch (Exception)
        {
            return false;
        }

        if (name.Length == 0 && id.Length == 0)
        {
            return false;
        }

        if (width < 4 || height < 4)
        {
            return false;
        }

        // 视觉上能点的类型；不在列表里的必须至少带一个可操作模式。
        var clickableType = type is "Button" or "Edit" or "CheckBox" or "RadioButton" or "ComboBox"
            or "MenuItem" or "ListItem" or "TabItem" or "Hyperlink" or "SplitButton" or "Slider" or "TreeItem";
        return clickableType || actions.Count > 0;
    }

    /// <summary>
    /// 截图 + 在图上给可操作控件编号画框。返回的元素清单里带桌面坐标，
    /// 所以调用方看图决定"点第几号"，再用清单里的 x/y 去点 —— 不要用图上的像素。
    /// </summary>
    public static (Shot Shot, List<object> Elements, bool Truncated) CaptureAnnotated(
        string path, int maxWidth, bool jpeg, string? window, int limit)
    {
        var elements = new List<object>();
        var boxes = new List<(int X, int Y, int W, int H, int N, string Label)>();
        var root = string.IsNullOrWhiteSpace(window)
            ? AutomationElement.RootElement
            : FindTopWindow(window!) ?? AutomationElement.RootElement;

        var (desktopLeft, desktopTop, desktopWidth, desktopHeight) = DesktopBounds();
        var desktopRight = desktopLeft + desktopWidth;
        var desktopBottom = desktopTop + desktopHeight;

        try
        {
            // 以前是 RootElement.FindAll(Descendants)，在「服务」「控制面板」这类
            // 上千项的 shell 视图上会把整个 UIA 通道拖死（实测 8 秒超时、后续命令全排队）。
            // 改成自己按控件视图逐层走：节点上限 + 时间预算，到点就带着已有结果返回。
            var (found, _) = WalkTree(root, 1500, 3000);
            var index = 0;
            foreach (var element in found)
            {
                if (elements.Count >= Math.Clamp(limit, 1, 40))
                {
                    break;
                }

                if (++index > 4000)
                {
                    break;
                }

                if (!IsActionable(element, out var name, out var type, out var id,
                        out var x, out var y, out var width, out var height, out var actions))
                {
                    continue;
                }

                if (x >= desktopRight || y >= desktopBottom || x + width <= desktopLeft || y + height <= desktopTop)
                {
                    continue;
                }

                var number = elements.Count + 1;
                elements.Add(new
                {
                    n = number,
                    name,
                    type,
                    id,
                    @class = SafeClassName(element),
                    x,
                    y,
                    width,
                    height,
                    actions,
                });
                boxes.Add((x, y, width, height, number, name.Length == 0 ? type : name));
            }
        }
        catch (Exception)
        {
            // UIA 在某些窗口上会超时；已经收集到的照常返回。
        }

        var truncated = elements.Count >= Math.Clamp(limit, 1, 40);

        // 图按整屏抓，标注也按整屏坐标画，缩放后按同一比例缩框。
        var shot = Capture(path, maxWidth, jpeg);
        try
        {
            // 必须先读进内存再画：直接 new Bitmap(路径) 会锁住文件，再 Save 回同一路径必定失败。
            var bytes = File.ReadAllBytes(shot.Path);
            using var stream = new MemoryStream(bytes);
            using var bitmap = new Bitmap(stream);
            var ratio = bitmap.Width / (double)Math.Max(1, shot.DesktopWidth);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                using var pen = new Pen(Color.FromArgb(235, 255, 92, 92), 2);
                using var fill = new SolidBrush(Color.FromArgb(215, 20, 20, 24));
                using var font = new Font("Segoe UI", Math.Max(9f, 11f / (float)Math.Max(0.4, ratio)), FontStyle.Bold);
                using var textBrush = new SolidBrush(Color.White);

                foreach (var box in boxes)
                {
                    var left = (box.X - desktopLeft) * ratio;
                    var top = (box.Y - desktopTop) * ratio;
                    var width = box.W * ratio;
                    var height = box.H * ratio;
                    graphics.DrawRectangle(pen, (float)left, (float)top, (float)Math.Max(2, width), (float)Math.Max(2, height));

                    var label = box.N.ToString();
                    var size = graphics.MeasureString(label, font);
                    // 任务栏那种很窄的按钮排在一起时，编号横向会挤成一团：单双号上下错开一行。
                    var lift = width < 30 ? (box.N % 2) * (size.Height + 3) : 0;
                    var badge = new RectangleF((float)left - 1, (float)top - size.Height - 2 - (float)lift,
                        size.Width + 8, size.Height + 1);
                    graphics.FillRectangle(fill, badge);
                    graphics.DrawString(label, font, textBrush, badge.X + 4, badge.Y);
                }
            }

            if (jpeg)
            {
                SaveJpeg(bitmap, shot.Path);
            }
            else
            {
                bitmap.Save(shot.Path, ImageFormat.Png);
            }
        }
        catch (Exception)
        {
            // 画标注失败不该让"图已经拍到了"这件事作废。
        }

        return (shot, elements, truncated);
    }

    private static string SafeClassName(AutomationElement element)
    {
        try
        {
            return Trim(element.Current.ClassName, 60);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    // ------------------------------------------------------------ 窗口

    private const int SwRestore = 9;
    private const int SwMinimize = 6;
    private const int SwMaximize = 3;
    private const uint WmClose = 0x0010;
    private const uint SwpNoZOrder = 0x0004;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>
    /// 按标题找窗口。同标题有好几个时（比如开了两个「无标题 - Notepad」），
    /// 优先拿前台上那个——用户当下看着的、agent 刚才在操作的多半就是它；
    /// 没有前台匹配才退回第一个。返回匹配数，好让回执说清"我动的是哪一个"。
    /// </summary>
    private static (IntPtr Handle, int Matches, bool Foreground) FindWindowHandle(string? title, long handle)
    {
        if (handle != 0)
        {
            return (new IntPtr(handle), 1, false);
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return (IntPtr.Zero, 0, false);
        }

        var matches = new List<IntPtr>();
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window))
            {
                return true;
            }

            var text = new System.Text.StringBuilder(512);
            GetWindowText(window, text, text.Capacity);
            if (text.ToString().Contains(title!, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(window);
            }

            return true;
        }, IntPtr.Zero);

        if (matches.Count == 0)
        {
            return (IntPtr.Zero, 0, false);
        }

        var foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero && matches.Contains(foreground))
        {
            return (foreground, matches.Count, true);
        }

        return (matches[0], matches.Count, false);
    }

    private static string HandleText(IntPtr window, int matches, bool foreground)
    {
        var text = $"handle=0x{window.ToInt64():X}";
        if (matches > 1)
        {
            text += $"，同标题有 {matches} 个，动的是{(foreground ? "当前前台" : "最先找到")}那个；"
                    + "要精确指定就给 --handle（windows 命令里有）";
        }

        return text;
    }

    /// <summary>
    /// 管窗口：activate / maximize / minimize / restore / close / move。
    /// 按标题找第一个可见的匹配窗口；给了 handle 就按 handle。
    /// </summary>
    public static (bool Ok, string Message) ControlWindow(
        string? title, long handle, string action, int x, int y, int width, int height, bool force = false)
    {
        var (window, matches, foreground) = FindWindowHandle(title, handle);
        if (window == IntPtr.Zero)
        {
            return (false, $"没找到窗口：{(string.IsNullOrWhiteSpace(title) ? "handle=" + handle : title)}。"
                           + "windows 命令能列出当前所有可见窗口的准确标题。");
        }

        var where = HandleText(window, matches, foreground);

        var name = new System.Text.StringBuilder(512);
        GetWindowText(window, name, name.Capacity);
        var label = string.IsNullOrWhiteSpace(name.ToString()) ? "（无标题窗口）" : name.ToString();

        switch (action.ToLowerInvariant())
        {
            case "activate":
                if (IsIconic(window))
                {
                    ShowWindow(window, SwRestore);
                }

                var brought = SetForegroundWindow(window);
                return (true, (brought
                    ? $"已切到前台：{label}"
                    : $"已请求切到前台：{label}，但系统没同意（Windows 只允许前台进程抢焦点）。"
                      + "可以先用 key --keys Alt 点一下，或直接按坐标点标题栏。")
                    + $"（{where}）");

            case "maximize":
                ShowWindow(window, SwMaximize);
                return (true, $"已最大化：{label}（现在 IsZoomed={IsZoomed(window)}，{where}）");

            case "minimize":
                ShowWindow(window, SwMinimize);
                return (true, $"已最小化：{label}（{where}）");

            case "restore":
                ShowWindow(window, SwRestore);
                return (true, $"已还原：{label}（{where}）");

            case "close":
                // 标题里的 * 是"有改动没保存"的通用标记（记事本、Word、各种编辑器都这么写）。
                // 这时发 WM_CLOSE 会弹「要保存吗」，agent 再去点按钮很容易点错——点「不保存」就把人写的东西丢了。
                if (!force && label.Contains('*'))
                {
                    return (false, $"「{label}」标题带 *，说明有改动没保存，现在关会弹「要保存吗」，点错就丢内容。"
                                   + "要保住内容：先 key --keys Ctrl+S（或点「保存」）再关；"
                                   + "确实不要了：加 --force 再来一次。");
                }

                PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(160);
                var stillThere = IsWindowVisible(window);
                return (true, (stillThere
                    ? $"已发送关闭请求：{label}（窗口还在，大概率弹了「要保存吗」——capture 看一眼再决定点哪个）"
                    : $"已关闭：{label}") + $"（{where}）");

            case "move":
            {
                var w = Math.Max(120, width);
                var h = Math.Max(80, height);
                var moved = SetWindowPos(window, IntPtr.Zero, x, y, w, h, SwpNoZOrder);
                return (moved, moved ? $"已把 {label} 移到 ({x},{y})，大小 {w}×{h}（{where}）" : "移动失败。");
            }

            default:
                return (false, "action 只能是 activate / maximize / minimize / restore / close / move。");
        }
    }

    // ------------------------------------------------------------ 不休眠

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private static System.Threading.Timer? _awakeTimer;
    private static DateTime _awakeUntil = DateTime.MinValue;

    /// <summary>
    /// 让子会话别睡、别黑屏、别锁屏。默认一直有效，给了 seconds 就到点自动恢复。
    /// 只影响"电源策略"，不会真的动鼠标键盘，也不会阻止屏保密码。
    /// </summary>
    public static (bool Ok, string Message) KeepAwake(bool enabled, int seconds)
    {
        _awakeTimer?.Dispose();
        _awakeTimer = null;

        if (!enabled)
        {
            SetThreadExecutionState(EsContinuous);
            _awakeUntil = DateTime.MinValue;
            return (true, "已恢复正常的电源策略（系统可以照常休眠/熄屏）。");
        }

        var flags = SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
        if (flags == 0)
        {
            return (false, "SetThreadExecutionState 调用失败（当前桌面对电源策略没权限）。");
        }

        if (seconds > 0)
        {
            _awakeUntil = DateTime.UtcNow.AddSeconds(seconds);
            _awakeTimer = new System.Threading.Timer(_ =>
            {
                SetThreadExecutionState(EsContinuous);
                _awakeUntil = DateTime.MinValue;
            }, null, TimeSpan.FromSeconds(seconds), System.Threading.Timeout.InfiniteTimeSpan);

            return (true, $"已保持唤醒 {seconds} 秒（到 {_awakeUntil.ToLocalTime():HH:mm:ss} 自动恢复）。");
        }

        _awakeUntil = DateTime.MaxValue;
        return (true, "已保持唤醒，直到 keep-awake --off（或子会话注销）。");
    }

    // ------------------------------------------------------------ 供 Program 分支用的小工具

    /// <summary>读参数里的矩形；缺省返回 null。</summary>
    public static (int X, int Y, int W, int H)? Rected(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("rect", out var rect)
            || rect.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        int Read(string name)
        {
            return rect.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                ? value.GetInt32()
                : 0;
        }

        var width = Read("w") is 0 ? Read("width") : Read("w");
        var height = Read("h") is 0 ? Read("height") : Read("h");
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        return (Read("x"), Read("y"), width, height);
    }
}
