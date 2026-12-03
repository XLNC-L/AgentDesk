using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

namespace AgentDesk.Agent;

/// <summary>
/// 自绘界面的兜底：UIA 里拿不到控件（QQ NT、Electron、游戏面板、纯画布）时，
/// 直接认屏幕上的字，把每行文字的桌面坐标交出去。
/// 用的是 Windows 自带 OCR，不装第三方引擎。
/// </summary>
internal static partial class AgentOps
{
    /// <summary>一行被认出来的字：文本 + 桌面坐标下的外框。</summary>
    /// <param name="Words">这行里每个词的框。菜单「文件 编辑 查看」会被认成一行，
    /// 只按整行中心点会点到隔壁的「编辑」——要按词切出真正的子框。</param>
    public readonly record struct OcrText(string Text, int X, int Y, int Width, int Height, OcrWord[]? Words = null);

    /// <summary>一个词的文本与桌面坐标下的框。</summary>
    public readonly record struct OcrWord(string Text, int X, int Y, int Width, int Height);

    public static (bool Ok, string Message, object? Data) RecognizeOcr(
        string path, string? find, int maxWidth, bool annotate, string? window, int pid)
    {
        var target = window is null && pid <= 0 ? (OcrTarget?)null : ResolveWindow(window, pid);
        var region = target?.Rect ?? VirtualScreen();

        using var bitmap = CaptureRegion(path, region, out var shotWidth, out var shotHeight);
        var (texts, language) = ReadText(path, region);

        // 只留前 200 行：全屏认一遍经常几百行，全塞回去一条消息就把 agent 的上下文吃掉半截。
        const int limit = 200;
        var truncated = texts.Count > limit;
        var kept = truncated ? texts.Take(limit).ToList() : texts;

        var hitCount = 0;
        var approximate = false;
        string? approximateSample = null;
        string? matchSummary = null;
        object? matches = null;
        if (!string.IsNullOrWhiteSpace(find))
        {
            var hits = MatchText(kept, find!);
            hitCount = hits.Count;

            if (hitCount == 0)
            {
                // 被别的窗口压住时只能认到露出来的那部分，这时候"没找到"多半不是字太小。
                var hint = target is { Foreground: false }
                    ? $"\n目标窗口「{target.Value.Title}」现在不在前台，被挡住的地方认不到。"
                      + "先 window --action activate 把它切上来，再试一次。"
                    : string.Empty;

                return (false,
                    $"这屏上没找到「{find}」。认出 {texts.Count} 行字（{language}），"
                    + "可能字太小、被遮挡，或者不在这个窗口里。可以试试去掉 --window 扩大范围，"
                    + "或者先截图自己看一眼。" + hint,
                    new { path, language, window = target?.Title, lines = Lite(kept) });
            }

            approximate = hits.All(h => h.Approximate);
            var first = hits[0];
            var cx = first.Box.X + first.Box.Width / 2;
            var cy = first.Box.Y + first.Box.Height / 2;
            approximateSample = first.Matched;

            matches = hits.Select(hit => new
            {
                // text 是整行（界面上看到的样子），matched 是真正对上的那几个字：
                // 「文件编辑查看」被认成一行时，matched=文件、坐标也只框住「文件」。
                text = hit.Line.Text,
                matched = hit.Matched,
                x = hit.Box.X + hit.Box.Width / 2,
                y = hit.Box.Y + hit.Box.Height / 2,
                width = hit.Box.Width,
                height = hit.Box.Height,
                left = hit.Box.X,
                top = hit.Box.Y,
                approximate = hit.Approximate,
                confidence = Math.Round(hit.Score, 2),
            }).ToList();

            matchSummary = approximate
                ? $"「{find}」没有一字不差的命中，按近似匹配给了 {hitCount} 处；"
                  + $"最像的是「{first.Matched}」（中心 {cx},{cy}）。动手前先看一眼标注图。"
                : $"「{find}」命中 {hitCount} 处；最合适的「{first.Matched}」在 ({cx},{cy})"
                  + $"（框 {first.Box.Width}x{first.Box.Height}）。想一步到位就加 --click。";
        }

        var annotated = annotate ? AnnotateOcr(path, bitmap, kept, region, maxWidth) : null;

        var head = annotated is null
            ? $"{path} · 区域 {region.Width}x{region.Height}"
            : $"{annotated} · 区域 {region.Width}x{region.Height}";

        var message = (target is null ? head : head + $"\n目标窗口：{target.Value.Title}")
                      + $"\n认出 {texts.Count} 行字（{language}）{(truncated ? $"，清单只列前 {limit} 行" : string.Empty)}。"
                      + "\n清单里的 x/y/width/height 是桌面坐标，直接拿去 click / drag；别用图上的像素。";

        // 目标不在前台时，抓到的是压在它上面的那个窗口的像素：认出来的字可能属于别人，
        // 坐标点下去也会落到别人身上。这条警告放在最前面，别指望调用方自己去翻 JSON。
        if (target is { Foreground: false })
        {
            message = $"⚠ 目标窗口「{target.Value.Title}」现在不在前台，屏幕上这块是别的窗口压着的。"
                      + "认出来的字和坐标都可能属于前台那个窗口，先 window --action activate 再操作；"
                      + (find is null ? string.Empty : "要直接点就加 --auto-activate（会先切过去再认一遍）。")
                      + "\n" + message;
        }

        if (matchSummary is not null)
        {
            message += "\n" + matchSummary;
        }

        if (target is not null && target.Value.SameTitle > 1)
        {
            message += $"\n注意：标题里带「{window}」的窗口有 {target.Value.SameTitle} 个，这次认的是「{target.Value.Title}」。"
                       + "点错了就把 --window 写得更完整些。";
        }

        return (true, message, new
        {
            path,
            annotated,
            language,
            window = target is null ? null : new { title = target.Value.Title, handle = target.Value.Handle, foreground = target.Value.Foreground },
            region = new { x = region.X, y = region.Y, width = region.Width, height = region.Height },
            width = shotWidth,
            height = shotHeight,
            truncated,
            lines = Lite(kept),
            matches,
        });
    }

    /// <summary>回执里的行清单不带词框：词框只在内部定位用，吐出去只是把 JSON 撑大。</summary>
    private static object Lite(IEnumerable<OcrText> texts) =>
        texts.Select(t => new { t.Text, t.X, t.Y, t.Width, t.Height }).ToList();

    /// <summary>一条命中：哪一行、真正框住的是哪块、像不像、多像、对上的是哪几个字。</summary>
    private readonly record struct MatchHit(OcrText Line, Rectangle Box, bool Approximate, double Score, string Matched);

    private static List<MatchHit> MatchText(List<OcrText> texts, string find)
    {
        var needle = Normalize(find);
        var hits = new List<MatchHit>();
        if (needle.Length == 0)
        {
            return hits;
        }

        foreach (var text in texts)
        {
            var (hay, owners) = Flatten(text);
            if (hay.Length < needle.Length)
            {
                continue;
            }

            // 先精确：子串出现在这一行的某个位置，就按那个位置切出子框。
            var index = hay.IndexOf(needle, StringComparison.Ordinal);
            if (index >= 0)
            {
                hits.Add(new MatchHit(
                    text,
                    BoxOf(text, owners, index, needle.Length),
                    false,
                    1.0,
                    hay.Substring(index, needle.Length)));
                continue;
            }

            // OCR 常把形近字认错：「免费」认成「免彗」，「文件」认成「文侔」。
            // 一字不差找不到时退一步做近似：滑动窗口逐字比对，够像就算，但标成近似让调用方知道。
            var best = 0.0;
            var bestStart = -1;
            for (var start = 0; start + needle.Length <= hay.Length; start++)
            {
                var same = 0;
                for (var i = 0; i < needle.Length; i++)
                {
                    if (hay[start + i] == needle[i])
                    {
                        same++;
                    }
                }

                var score = (double)same / needle.Length;
                if (score > best)
                {
                    best = score;
                    bestStart = start;
                }
            }

            // 短词（2～3 字）容一个字，长词按 75% 算：都是"人眼看一眼就知道是它"的量级。
            var tolerant = needle.Length <= 3
                ? best * needle.Length >= needle.Length - 1
                : best >= 0.75;

            if (tolerant && best < 1.0 && bestStart >= 0)
            {
                hits.Add(new MatchHit(
                    text,
                    BoxOf(text, owners, bestStart, needle.Length),
                    true,
                    best,
                    hay.Substring(bestStart, needle.Length)));
            }
        }

        if (hits.Count > 1)
        {
            hits.Sort((a, b) => b.Score.CompareTo(a.Score));
        }

        return hits;
    }

    private static string Normalize(string s)
    {
        var builder = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (!char.IsWhiteSpace(c))
            {
                builder.Append(char.ToUpperInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// 把一行摊平成"逐字的字符串 + 每个字属于哪个词"，方便在原字串里定位后用词的框拼出子框。
    /// </summary>
    private static (string Hay, int[] Owners) Flatten(OcrText line)
    {
        if (line.Words is null || line.Words.Length == 0)
        {
            return (Normalize(line.Text), Array.Empty<int>());
        }

        var chars = new List<char>();
        var owners = new List<int>();

        for (var w = 0; w < line.Words.Length; w++)
        {
            foreach (var c in line.Words[w].Text)
            {
                if (char.IsWhiteSpace(c))
                {
                    continue;
                }

                chars.Add(char.ToUpperInvariant(c));
                owners.Add(w);
            }
        }

        return (new string(chars.ToArray()), owners.ToArray());
    }

    /// <summary>
    /// 命中的几个字落在哪些词上，就把这些词的外框并起来。菜单「文件 编辑 查看」被认成一行时，
    /// 点「文件」拿到的是「文件」自己的框，而不是整行中心（那个点其实落在「编辑」上）。
    /// </summary>
    private static Rectangle BoxOf(OcrText line, int[] owners, int start, int length)
    {
        var fallback = new Rectangle(line.X, line.Y, line.Width, line.Height);
        if (owners.Length == 0 || start < 0 || start + length > owners.Length)
        {
            return fallback;
        }

        var left = int.MaxValue;
        var top = int.MaxValue;
        var right = 0;
        var bottom = 0;

        for (var i = start; i < start + length; i++)
        {
            var word = line.Words![owners[i]];
            left = Math.Min(left, word.X);
            top = Math.Min(top, word.Y);
            right = Math.Max(right, word.X + word.Width);
            bottom = Math.Max(bottom, word.Y + word.Height);
        }

        return right > left && bottom > top ? Rectangle.FromLTRB(left, top, right, bottom) : fallback;
    }

    /// <summary>OCR 常把「查看」认成「查 看」：两个汉字之间的空格抹掉，英文单词之间的不动。</summary>
    private static string Tidy(string text)
    {
        if (text.Length < 3)
        {
            return text.Trim();
        }

        var builder = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == ' ' && i > 0 && i + 1 < text.Length && IsCjk(text[i - 1]) && IsCjk(text[i + 1]))
            {
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    private static bool IsCjk(char c) => c is >= '\u4E00' and <= '\u9FFF';

    private static Rectangle VirtualScreen() =>
        new(GetSystemMetrics(SmXVirtualScreen), GetSystemMetrics(SmYVirtualScreen),
            Math.Max(1, GetSystemMetrics(SmCxVirtualScreen)), Math.Max(1, GetSystemMetrics(SmCyVirtualScreen)));

    private readonly record struct OcrTarget(Rectangle Rect, string Title, long Handle, int SameTitle, bool Foreground);

    private static OcrTarget ResolveWindow(string? window, int pid)
    {
        // 顶层窗口枚举很快，别为了找一个标题去遍历整棵 UIA 树。
        OcrTarget? best = null;
        var foreground = GetForegroundWindow().ToInt64();
        var count = 0;
        var byPid = pid > 0;

        foreach (AutomationElement element in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition))
        {
            var name = element.Current.Name;

            // 播放器、文档编辑器这类窗口标题跟着内容变（歌名、当前文件），按标题找随时会扑空，
            // 给了 --pid 就认进程，标题只当附加条件。
            if (byPid)
            {
                if (element.Current.ProcessId != pid)
                {
                    continue;
                }
            }
            else if (string.IsNullOrEmpty(name)
                     || !name.Contains(window!, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rect = element.Current.BoundingRectangle;
            if (rect.Width < 4 || rect.Height < 4)
            {
                continue;
            }

            count++;
            var handle = element.Current.NativeWindowHandle;
            var candidate = new OcrTarget(
                Rectangle.FromLTRB((int)rect.Left, (int)rect.Top, (int)rect.Right, (int)rect.Bottom),
                string.IsNullOrEmpty(name) ? $"(pid {pid} 的窗口，没有标题)" : name,
                handle,
                0,
                handle == foreground);

            // 同名窗口有好几个（开了一堆记事本）时，人眼正看着的那个才是要点的那个。
            best = best is null || handle == foreground ? candidate : best;
        }

        if (best is null)
        {
            throw new ArgumentException(byPid
                ? $"进程 {pid} 名下没有可用的顶层窗口（可能已经退出，或者窗口还没建出来）。先跑 windows 看看。"
                : $"没找到标题里带「{window}」的窗口。先跑 windows 看看现在有哪些窗口；"
                  + "标题会跟着内容变的程序（播放器、编辑器）改用 --pid 指定进程。");
        }

        return best.Value with { SameTitle = count };
    }

    private static Bitmap CaptureRegion(string path, Rectangle region, out int width, out int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var bitmap = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var destination = graphics.GetHdc();
            var source = GetDC(IntPtr.Zero);
            try
            {
                if (!BitBlt(destination, 0, 0, region.Width, region.Height, source, region.X, region.Y, SrcCopy | CaptureBlt))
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

        try
        {
            bitmap.Save(path, ImageFormat.Png);
        }
        catch (Exception)
        {
            // 预览路径可能正被读取方占着，重试一次足够。
            Thread.Sleep(80);
            bitmap.Save(path, ImageFormat.Png);
        }

        width = bitmap.Width;
        height = bitmap.Height;
        return bitmap;
    }

    private static (List<OcrText> Texts, string Language) ReadText(string path, Rectangle region)
    {
        // WinRT 的异步 API 在控制台进程里跑线程池更稳，别占着接收命令的那条线程等。
        return Task.Run(() =>
        {
            var file = StorageFile.GetFileFromPathAsync(path).AsTask().GetAwaiter().GetResult();

            using var stream = file.OpenAsync(FileAccessMode.Read).AsTask().GetAwaiter().GetResult();
            var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
            using var bitmap = decoder
                .GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                .AsTask().GetAwaiter().GetResult();

            // 优先中文：界面上的字绝大多数是中文，用英文引擎会认成一堆乱码。
            var engine = OcrEngine.TryCreateFromLanguage(new Language("zh-Hans-CN"))
                         ?? OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null)
            {
                throw new InvalidOperationException(
                    "这台机器没有可用的 OCR 语言包。到「设置 → 时间和语言 → 语言」里给中文加上「光学字符识别」，装完重启 Agent。");
            }

            var result = engine.RecognizeAsync(bitmap).AsTask().GetAwaiter().GetResult();
            var texts = new List<OcrText>();

            foreach (var line in result.Lines)
            {
                double left = double.MaxValue, top = double.MaxValue, right = 0, bottom = 0;
                var words = new List<OcrWord>(line.Words.Count);

                foreach (var word in line.Words)
                {
                    var rect = word.BoundingRect;
                    left = Math.Min(left, rect.X);
                    top = Math.Min(top, rect.Y);
                    right = Math.Max(right, rect.X + rect.Width);
                    bottom = Math.Max(bottom, rect.Y + rect.Height);

                    if (rect.Width >= 1 && rect.Height >= 1)
                    {
                        words.Add(new OcrWord(
                            word.Text,
                            region.X + (int)rect.X,
                            region.Y + (int)rect.Y,
                            (int)rect.Width,
                            (int)rect.Height));
                    }
                }

                if (right <= left || string.IsNullOrWhiteSpace(line.Text))
                {
                    continue;
                }

                var boxWidth = (int)(right - left);
                var boxHeight = (int)(bottom - top);

                // 滚动条纹理、边框阴影经常被认成一两个字，框还特别窄特别高。
                // 这种东西点下去就是点空白，宁可丢掉。
                if (boxWidth < 8 || boxHeight < 6)
                {
                    continue;
                }

                if (boxHeight > boxWidth * 3 && boxWidth < 24)
                {
                    continue;
                }

                texts.Add(new OcrText(
                    Tidy(line.Text),
                    region.X + (int)left,
                    region.Y + (int)top,
                    boxWidth,
                    boxHeight,
                    words.ToArray()));
            }

            // 从上到下、从左到右：agent 读清单时顺序和眼睛看到的一致，找东西快。
            texts.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
            return (texts, engine.RecognizerLanguage.LanguageTag);
        }).GetAwaiter().GetResult();
    }

    private static string AnnotateOcr(string source, Bitmap bitmap, List<OcrText> texts, Rectangle region, int maxWidth)
    {
        using var copy = new Bitmap(bitmap);
        using (var graphics = Graphics.FromImage(copy))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.FromArgb(220, 255, 72, 72), 2);
            using var font = new Font("Consolas", 10);
            using var brush = new SolidBrush(Color.FromArgb(255, 255, 214, 0));

            var index = 1;
            foreach (var text in texts)
            {
                var box = new Rectangle(text.X - region.X, text.Y - region.Y, text.Width, text.Height);
                graphics.DrawRectangle(pen, box);
                graphics.DrawString(index.ToString(), font, brush, box.X, Math.Max(0, box.Y - 13));
                index++;
            }
        }

        var target = Path.Combine(
            Path.GetDirectoryName(source)!,
            Path.GetFileNameWithoutExtension(source) + "-ocr.png");

        var final = maxWidth > 0 && copy.Width > maxWidth ? Downscale(copy, maxWidth) : copy;
        try
        {
            final.Save(target, ImageFormat.Png);
        }
        finally
        {
            if (!ReferenceEquals(final, copy))
            {
                final.Dispose();
            }
        }

        return target;
    }
}
