using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Cli;

/// <summary>
/// agentdesk-cli：给外部 agent（Claude Code、Codex、脚本）用的命令行入口。
/// <para>
/// 它只做两件事：把命令行参数翻译成 IPC 命令送进 Host，再把 Host 的响应交回去。
/// 所有参数名与 <see cref="Commands"/> 里的一致，不加额外抽象，方便对着文档直接拼。
/// </para>
/// </summary>
internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitFailed = 1;
    private const int ExitUsage = 2;
    private const int ExitNoHost = 3;
    private const int ExitNoName = 4;

    /// <summary>只看不动的命令：不需要报名字，因为不会在画面旁留下"谁在操作"。</summary>
    private static readonly HashSet<string> ReadOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "windows", "uia", "wait", "env", "whoami", "help", "audit", "prompt",
    };

    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch (IOException)
        {
            // 输出被重定向到不支持改编码的地方，保持默认即可。
        }

        var line = CommandLine.Parse(args);
        if (line.Command is null)
        {
            PrintHelp();
            return ExitUsage;
        }

        if (line.Command is "help" or "-h" or "--help")
        {
            PrintHelp();
            return ExitOk;
        }

        if (line.Command == "whoami")
        {
            PrintWhoami(line);
            return ExitOk;
        }

        if (line.Command == "prompt")
        {
            // 整段接入说明：让 AI 自己跑一次就能拿到"怎么用我"。
            Console.Out.WriteLine(PromptText.Build(HttpEndpointStore.Load()));
            return ExitOk;
        }

        var identity = ClientDetector.Identify(line.Get("client"));

        // wait / diff 要在本地反复调好几条命令，不能走"一条命令一次往返"那条路。
        // 名字的准入规则一样：没认出来就别动（这两个也只读，先放行）。
        var clientForBatch = identity.Name ?? (ReadOnly.Contains(line.Command) ? ClientDetector.AnonymousName : null);
        if (clientForBatch is null && !line.Has("anonymous"))
        {
            return RefuseNoName(line);
        }

        var caller = clientForBatch ?? (identity.Name ?? ClientDetector.AnonymousName);

        if (string.Equals(line.Command, "wait", StringComparison.OrdinalIgnoreCase))
        {
            return RunWait(line, caller);
        }

        if (string.Equals(line.Command, "diff", StringComparison.OrdinalIgnoreCase))
        {
            return RunDiff(line, caller);
        }

        var (command, payload, error) = Build(line);
        if (command is null)
        {
            Console.Error.WriteLine("用法错误：" + error);
            Console.Error.WriteLine("跑 `agentdesk-cli help` 看用法。");
            return ExitUsage;
        }

        // 动手的命令必须报名字：控制台顶部那行要写清"谁在操作"，匿名调用等于让人看天书。
        if (identity.Name is null && !ReadOnly.Contains(line.Command) && !line.Has("anonymous"))
        {
            return RefuseNoName(line);
        }

        var client = identity.Name ?? ClientDetector.AnonymousName;
        string raw;
        try
        {
            // 端点文件可能是上一次 Host 被强杀留下来的，先真连一下，好给出"服务没起"而不是"连接被拒"。
            if (!IpcClient.IsHostRunning())
            {
                Console.Error.WriteLine("后台服务没在运行（端点文件可能是旧的）。");
                Console.Error.WriteLine("先在控制台里点「启动并连接」，或者直接启动 AgentDesk 后台服务。");
                return ExitNoHost;
            }

            raw = new IpcClient { ClientName = client }.SendRaw(command, payload);
        }
        catch (InvalidOperationException ex)
        {
            // Host 没起来时这里是唯一会抛 InvalidOperationException 的地方（端点文件不存在）。
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine("先在控制台里点「启动并连接」，或者直接启动 AgentDesk 后台服务。");
            return ExitNoHost;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("调用失败：" + ex.Message);
            return ExitFailed;
        }

        return Report(line, command, raw);
    }

    /// <summary>没署名时的统一拒绝：提示三种署名方式，退出码 4。</summary>
    private static int RefuseNoName(CommandLine line)
    {
        Console.Error.WriteLine("认不出你是谁，这条命令先不执行。");
        Console.Error.WriteLine("报个名字再试，三选一：");
        Console.Error.WriteLine("  agentdesk-cli " + line.Command + " … --client \"你的工具名\"");
        Console.Error.WriteLine("  $env:AGENTDESK_CLIENT = \"你的工具名\"   （设一次，之后都算你的）");
        Console.Error.WriteLine("  确实不想署名：加 --anonymous");
        Console.Error.WriteLine("看看现在被认成了什么：agentdesk-cli whoami");
        return ExitNoName;
    }

    /// <summary>把命令行翻译成一条 IPC 命令。返回 null 命令表示参数不对。</summary>
    private static (string? Command, object? Payload, string? Error) Build(CommandLine line)
    {
        switch (line.Command)
        {
            case "status":
                return (Commands.Status, null, null);

            case "capture":
            {
                // 默认缩到 1280 宽：2560 的原图一张五兆多，agent 看一眼用不上那么大。
                // 要原图就显式 --max-width 0。
                var path = line.Get("out") ?? line.Get("path");
                var maxWidth = line.Has("max-width") ? line.GetInt("max-width", 0) : 1280;
                return (Commands.AgentCapture, new { path, maxWidth }, null);
            }

            case "click":
                if (!line.Has("x") || !line.Has("y"))
                {
                    return (null, null, "click 需要 --x 和 --y");
                }

                return (Commands.AgentClick, new
                {
                    x = line.GetInt("x", 0),
                    y = line.GetInt("y", 0),
                    button = line.Get("button") ?? "left",
                    clicks = line.Has("clicks") ? line.GetInt("clicks", 1) : 1,
                }, null);

            // 右键、双击都是 click 的变体，单独给个短名字省得记参数。
            case "rightclick":
            case "doubleclick":
            {
                if (!line.Has("x") || !line.Has("y"))
                {
                    return (null, null, line.Command + " 需要 --x 和 --y");
                }

                return (Commands.AgentClick, new
                {
                    x = line.GetInt("x", 0),
                    y = line.GetInt("y", 0),
                    button = line.Command == "rightclick" ? "right" : "left",
                    clicks = line.Command == "doubleclick" ? 2 : 1,
                }, null);
            }

            case "drag":
            {
                var from = ParsePoint(line.Get("from"));
                var to = ParsePoint(line.Get("to"));
                if (from is null || to is null)
                {
                    return (null, null, "drag 需要 --from \"x,y\" 和 --to \"x,y\"");
                }

                return (Commands.AgentDrag, new
                {
                    fromX = from.Value.X,
                    fromY = from.Value.Y,
                    toX = to.Value.X,
                    toY = to.Value.Y,
                    button = line.Get("button") ?? "left",
                    steps = line.Has("steps") ? line.GetInt("steps", 24) : 24,
                }, null);
            }

            case "clipboard":
            {
                var text = line.Get("set") ?? line.Get("text");
                return text is null
                    ? (Commands.AgentClipboardGet, null, null)
                    : (Commands.AgentClipboardSet, new { text }, null);
            }

            case "push":
            {
                var from = line.Get("from") ?? line.Get("file") ?? line.Get("path");
                if (string.IsNullOrWhiteSpace(from))
                {
                    return (null, null, "push 需要 --from \"本地文件路径\"");
                }

                return (Commands.PushFile, new
                {
                    from = Path.GetFullPath(from),
                    to = line.Get("to"),
                    allowDangerous = line.Has("allow-dangerous"),
                }, null);
            }

            case "move":
                if (!line.Has("x") || !line.Has("y"))
                {
                    return (null, null, "move 需要 --x 和 --y");
                }

                return (Commands.AgentMove, new { x = line.GetInt("x", 0), y = line.GetInt("y", 0) }, null);

            case "wheel":
                if (!line.Has("x") || !line.Has("y"))
                {
                    return (null, null, "wheel 需要 --x 和 --y");
                }

                return (Commands.AgentWheel, new
                {
                    x = line.GetInt("x", 0),
                    y = line.GetInt("y", 0),
                    delta = line.GetInt("delta", 120),
                }, null);

            case "type":
            {
                var text = line.Get("text");
                if (text is null)
                {
                    if (!Console.IsInputRedirected)
                    {
                        return (null, null, "type 需要 --text \"…\"（或把文本从标准输入管进来）");
                    }

                    text = Console.In.ReadToEnd();
                }

                return (Commands.AgentType, new { text }, null);
            }

            case "key":
            {
                var keys = line.Get("keys") ?? line.Get("key");
                return keys is null
                    ? (null, null, "key 需要 --keys \"Ctrl+S\"")
                    : (Commands.AgentKey, new { keys }, null);
            }

            case "windows":
                return (Commands.AgentWindows, null, null);

            case "uia":
                return (Commands.AgentUia, new
                {
                    depth = line.GetInt("depth", 5),
                    max = line.GetInt("max", 200),
                    window = line.Get("window"),
                }, null);

            case "shell":
            {
                var path = line.Get("path") ?? line.Get("exe");
                return string.IsNullOrWhiteSpace(path)
                    ? (null, null, "shell 需要 --path，例如 --path notepad.exe")
                    : (Commands.AgentShell, new
                    {
                        path,
                        arguments = line.Get("args") ?? string.Empty,
                        wait = line.Has("wait")
                            ? (line.Get("wait") is { Length: > 0 } raw && int.TryParse(raw, out var ms) ? ms : 3000)
                            : 0,
                        allowDangerous = line.Has("allow-dangerous"),
                    }, null);
            }

            case "start":
                return (Commands.Start, null, null);

            case "logoff":
                return (Commands.Logoff, new { allowDangerous = line.Has("allow-dangerous") }, null);

            case "shutdown":
                return (Commands.Shutdown, new { allowDangerous = line.Has("allow-dangerous") }, null);

            case "watch":
            {
                var on = !line.Has("off");
                return (Commands.WatchMode, new { enabled = on }, null);
            }

            case "takeover":
            {
                var released = line.Has("release") || line.Has("off");
                return (Commands.Takeover, new
                {
                    released,
                    seconds = line.Has("for") ? line.GetInt("for", 120) : 120,
                    reason = line.Get("reason"),
                }, null);
            }

            case "audit":
                return (Commands.Audit, new { tail = line.Has("tail") ? line.GetInt("tail", 20) : 20 }, null);

            case "block":
            {
                var blocked = !line.Has("off");
                return (Commands.SetInputBlock, new { blocked }, null);
            }

            case "env":
                return (Commands.Environment, null, null);

            default:
                return (null, null, "不认识的命令：" + line.Command);
        }
    }

    /// <summary>把 "x,y" / "x y" / "x*y" 解析成坐标。</summary>
    private static (int X, int Y)? ParsePoint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = raw.Split(new[] { ',', ' ', 'x', 'X' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        return int.TryParse(parts[0], out var x) && int.TryParse(parts[1], out var y) ? (x, y) : null;
    }

    /// <summary>把 UIA 清单打成人能读的表：类型、名字、矩形、能做什么。</summary>
    private static int PrintUia(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            var message = Text(root, "message");
            Console.Error.WriteLine(string.IsNullOrWhiteSpace(message) ? "没拿到控件树" : message);
            return ExitFailed;
        }

        var window = Text(data, "window");
        var nodes = data.TryGetProperty("nodes", out var list) && list.ValueKind == JsonValueKind.Array
            ? list
            : default;

        var count = nodes.ValueKind == JsonValueKind.Array ? nodes.GetArrayLength() : 0;
        var requested = Text(data, "requested");
        Console.Out.WriteLine($"窗口      {(string.IsNullOrWhiteSpace(window) ? "(整个桌面)" : window)}");
        if (Bool(data, "fallback"))
        {
            Console.Out.WriteLine($"          ↑ 没找到标题含「{requested}」的窗口，这份是退回整个桌面的结果。"
                                  + "先 windows 看真实标题，再 --window 重来。");
        }
        Console.Out.WriteLine($"控件      {count} 个" +
                              (Bool(data, "truncated") ? "（已截断，加 --max 或缩 --depth）" : string.Empty) +
                              $" · {Text(data, "elapsedMs")} ms");
        var desktopWidth = Text(data, "desktopWidth");
        var desktopHeight = Text(data, "desktopHeight");
        if (desktopWidth.Length > 0)
        {
            Console.Out.WriteLine($"桌面      {desktopWidth}x{desktopHeight}（表里的 x,y 就是桌面像素，可直接给 click / drag）");
        }

        Console.Out.WriteLine("类型\t名字\tx,y\t宽x高\t动作");

        if (count == 0)
        {
            return ExitOk;
        }

        foreach (var node in nodes.EnumerateArray())
        {
            var actions = node.TryGetProperty("actions", out var act) && act.ValueKind == JsonValueKind.Array
                ? string.Join(',', act.EnumerateArray().Select(a => a.GetString()))
                : string.Empty;
            Console.Out.WriteLine(string.Join('\t',
                Text(node, "type"),
                string.IsNullOrWhiteSpace(Text(node, "name")) ? "(无名)" : Text(node, "name"),
                $"{Text(node, "x")},{Text(node, "y")}",
                $"{Text(node, "width")}x{Text(node, "height")}",
                actions));
        }

        return ExitOk;
    }

    // ------------------------------------------------------------ wait / diff

    /// <summary>
    /// 等一个条件成立：窗口出现、窗口消失、状态到位、或者画面不再变化。
    /// 比让 agent 拍脑袋 sleep 5 靠谱——条件满足就立刻返回。
    /// </summary>
    private static int RunWait(CommandLine line, string client)
    {
        var wantWindow = line.Get("window");
        var wantGone = line.Get("gone");
        var wantState = line.Get("state");
        var wantStable = line.Has("stable");

        if (wantWindow is null && wantGone is null && wantState is null && !wantStable)
        {
            Console.Error.WriteLine("wait 至少要给一个条件：");
            Console.Error.WriteLine("  --window \"记事本\"    等这个窗口出现");
            Console.Error.WriteLine("  --gone \"记事本\"      等这个窗口消失");
            Console.Error.WriteLine("  --state Running      等会话状态变成这个值");
            Console.Error.WriteLine("  --stable             等画面不再变化（连续两次抓图完全一致）");
            Console.Error.WriteLine("可加 --timeout 30 --interval 400");
            return ExitUsage;
        }

        var timeout = Math.Max(1, line.GetInt("timeout", 30));
        var interval = Math.Max(100, line.GetInt("interval", 400));
        var deadline = DateTime.UtcNow.AddSeconds(timeout);

        IpcClient Ipc() => new() { ClientName = client };

        if (!IpcClient.IsHostRunning())
        {
            Console.Error.WriteLine("后台服务没在运行（端点文件可能是旧的）。");
            return ExitNoHost;
        }

        var previousShot = string.Empty;
        var stableHits = 0;
        var started = DateTime.UtcNow;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (wantWindow is not null && WindowPresent(Ipc(), wantWindow))
                {
                    return Waited("窗口出现了", wantWindow, started);
                }

                if (wantGone is not null && !WindowPresent(Ipc(), wantGone))
                {
                    return Waited("窗口消失了", wantGone, started);
                }

                if (wantState is not null && StateIs(Ipc(), wantState))
                {
                    return Waited("状态到了", wantState, started);
                }

                if (wantStable)
                {
                    var shot = Path.Combine(Path.GetTempPath(), $"agentdesk-wait-{Environment.ProcessId}.jpg");
                    var raw = Ipc().SendRaw(Commands.AgentCapture, new { path = shot, maxWidth = 640 });
                    if (ReadOk(raw) && File.Exists(shot))
                    {
                        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(shot)));
                        if (hash == previousShot)
                        {
                            stableHits++;
                            if (stableHits >= 2)
                            {
                                return Waited("画面稳定了", shot, started);
                            }
                        }
                        else
                        {
                            stableHits = 0;
                            previousShot = hash;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("等待中出错：" + ex.Message);
                return ExitFailed;
            }

            Thread.Sleep(interval);
        }

        Console.Error.WriteLine($"等了 {timeout} 秒还没等到：" +
                                string.Join(" ", new[] { wantWindow, wantGone, wantState }.Where(s => s is not null)) +
                                (wantStable ? " 画面稳定" : string.Empty));
        return ExitFailed;
    }

    private static int Waited(string what, string detail, DateTime started)
    {
        var ms = (DateTime.UtcNow - started).TotalMilliseconds;
        Console.Out.WriteLine($"{what}：{detail}（{ms:F0} ms）");
        return ExitOk;
    }

    private static bool WindowPresent(IpcClient ipc, string titleFragment)
    {
        var raw = ipc.SendRaw(Commands.AgentWindows, null);
        if (!ReadOk(raw))
        {
            return false;
        }

        using var document = JsonDocument.Parse(raw);
        if (!document.RootElement.TryGetProperty("data", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var window in list.EnumerateArray())
        {
            var title = Text(window, "title");
            if (title.Length > 0 && title.Contains(titleFragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool StateIs(IpcClient ipc, string wanted)
    {
        var raw = ipc.SendRaw(Commands.Status, null);
        if (!ReadOk(raw))
        {
            return false;
        }

        using var document = JsonDocument.Parse(raw);
        return string.Equals(Text(document.RootElement, "state"), wanted, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 抓一张图并和基准比。<c>--since 基准.png</c> 给基准；不给就只抓这一张当基准，
    /// 顺带把路径打出来，下次用它。
    /// </summary>
    private static int RunDiff(CommandLine line, string client)
    {
        var since = line.Get("since");
        var threshold = Math.Max(0, line.GetInt("threshold", 8));
        var currentPath = line.Get("out")
                          ?? Path.Combine(Path.GetTempPath(), $"agentdesk-diff-{DateTime.Now:HHmmss}.png");
        var maxWidth = line.Has("max-width") ? line.GetInt("max-width", 0) : 0;

        if (!IpcClient.IsHostRunning())
        {
            Console.Error.WriteLine("后台服务没在运行（端点文件可能是旧的）。");
            return ExitNoHost;
        }

        var raw = new IpcClient { ClientName = client }
            .SendRaw(Commands.AgentCapture, new { path = currentPath, maxWidth });
        if (!ReadOk(raw))
        {
            Console.Error.WriteLine("抓图失败：" + Text(Parse(raw).RootElement, "message"));
            return ExitFailed;
        }

        if (since is null)
        {
            Console.Out.WriteLine($"基准图  {currentPath}");
            Console.Out.WriteLine("下次这么比：agentdesk-cli diff --since \"" + currentPath + "\"");
            return ExitOk;
        }

        if (!File.Exists(since))
        {
            Console.Error.WriteLine("找不到基准图：" + since);
            return ExitUsage;
        }

        try
        {
            using var before = new Bitmap(since);
            using var after = new Bitmap(currentPath);

            if (before.Width != after.Width || before.Height != after.Height)
            {
                Console.Out.WriteLine($"尺寸变了：{before.Width}x{before.Height} → {after.Width}x{after.Height}");
                Console.Out.WriteLine($"当前图  {currentPath}");
                return ExitOk;
            }

            var result = MeasureChange(before, after, threshold);
            Console.Out.WriteLine($"变化      {result.Ratio:P2}（{result.Changed:N0} 像素，阈值 {threshold}）");
            if (result.Changed == 0)
            {
                Console.Out.WriteLine("结论      两张图一样");
            }
            else
            {
                Console.Out.WriteLine($"区域      x={result.Left} y={result.Top} {result.Width}x{result.Height}");
            }

            Console.Out.WriteLine($"当前图    {currentPath}");
            return ExitOk;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("比图失败：" + ex.Message);
            return ExitFailed;
        }
    }

    private readonly record struct ChangeInfo(int Changed, double Ratio, int Left, int Top, int Width, int Height);

    /// <summary>逐像素比：每个通道差超过阈值才算变化，顺便框出变化所在的矩形。</summary>
    private static ChangeInfo MeasureChange(Bitmap before, Bitmap after, int threshold)
    {
        var width = before.Width;
        var height = before.Height;
        var rect = new Rectangle(0, 0, width, height);
        var changed = 0;
        var left = int.MaxValue;
        var top = int.MaxValue;
        var right = -1;
        var bottom = -1;

        var a = before.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var b = after.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bufferA = new byte[a.Stride * height];
            var bufferB = new byte[b.Stride * height];
            System.Runtime.InteropServices.Marshal.Copy(a.Scan0, bufferA, 0, bufferA.Length);
            System.Runtime.InteropServices.Marshal.Copy(b.Scan0, bufferB, 0, bufferB.Length);

            for (var y = 0; y < height; y++)
            {
                var row = y * a.Stride;
                for (var x = 0; x < width; x++)
                {
                    var offset = row + x * 4;
                    var delta = Math.Abs(bufferA[offset] - bufferB[offset])
                                + Math.Abs(bufferA[offset + 1] - bufferB[offset + 1])
                                + Math.Abs(bufferA[offset + 2] - bufferB[offset + 2]);
                    if (delta <= threshold)
                    {
                        continue;
                    }

                    changed++;
                    if (x < left) left = x;
                    if (y < top) top = y;
                    if (x > right) right = x;
                    if (y > bottom) bottom = y;
                }
            }
        }
        finally
        {
            before.UnlockBits(a);
            after.UnlockBits(b);
        }

        if (changed == 0)
        {
            return new ChangeInfo(0, 0, 0, 0, 0, 0);
        }

        return new ChangeInfo(changed, changed / (double)(width * height), left, top, right - left + 1, bottom - top + 1);
    }

    private static JsonDocument Parse(string raw) => JsonDocument.Parse(raw);

    /// <summary>告诉调用方"你现在被认成谁、凭什么"，排查识别问题时用。</summary>
    private static void PrintWhoami(CommandLine line)
    {
        var who = ClientDetector.Identify(line.Get("client"));
        if (who.Name is null)
        {
            Console.Out.WriteLine("调用方  认不出来（没有 --client、没有 AGENTDESK_CLIENT，父进程链里也没有认识的 agent）");
            Console.Out.WriteLine("动手的命令会被拒绝；报个名字就能过，或者加 --anonymous 明确不署名。");
            return;
        }

        Console.Out.WriteLine($"调用方  {who.Name}（{who.Source}）");
    }

    private static int Report(CommandLine line, string command, string raw)
    {
        if (line.Has("json"))
        {
            Console.Out.WriteLine(raw);
            return ReadOk(raw) ? ExitOk : ExitFailed;
        }

        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;

        if (command == Commands.Status)
        {
            PrintStatus(root);
            return ExitOk;
        }

        if (command == Commands.AgentWindows && root.TryGetProperty("data", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            Console.Out.WriteLine("handle\tpid\tclass\ttitle");
            foreach (var window in list.EnumerateArray())
            {
                Console.Out.WriteLine(string.Join('\t',
                    Text(window, "handle"), Text(window, "pid"), Text(window, "class"), Text(window, "title")));
            }

            return ExitOk;
        }

        if (command == Commands.AgentUia)
        {
            return PrintUia(root);
        }

        if (command == Commands.AgentClipboardGet)
        {
            var clip = Text(root, "message");
            Console.Out.WriteLine(string.IsNullOrEmpty(clip) ? "（剪贴板是空的）" : clip);
            return ExitOk;
        }

        if (command == Commands.Audit)
        {
            return PrintAudit(root);
        }

        var ok = !root.TryGetProperty("ok", out var okValue) || okValue.ValueKind != JsonValueKind.False;
        var message = root.TryGetProperty("message", out var messageValue) ? messageValue.GetString() : null;

        if (ok)
        {
            Console.Out.WriteLine(string.IsNullOrWhiteSpace(message) ? "完成" : message);
            return ExitOk;
        }

        Console.Error.WriteLine(string.IsNullOrWhiteSpace(message) ? "失败" : message);
        return ExitFailed;
    }

    private static int PrintAudit(JsonElement root)
    {
        var message = Text(root, "message");
        if (!root.TryGetProperty("data", out var data))
        {
            Console.Out.WriteLine(string.IsNullOrWhiteSpace(message) ? "没有审计记录" : message);
            return ExitOk;
        }

        var path = Text(data, "path");
        Console.Out.WriteLine($"审计日志  {path}");

        if (!data.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
        {
            return ExitOk;
        }

        var count = 0;
        foreach (var entry in lines.EnumerateArray())
        {
            count++;
            if (!TryReadAuditLine(entry.GetString(), out var at, out var caller, out var command,
                    out var ok, out var text, out var elapsed))
            {
                Console.Out.WriteLine("  " + entry.GetString());
                continue;
            }

            var time = DateTimeOffset.TryParse(at, out var parsed) ? parsed.ToLocalTime().ToString("HH:mm:ss") : at;
            var mark = ok ? "✓" : "✗";
            Console.Out.WriteLine($"  {time}  {mark}  {caller}  {CommandText.Describe(command)}  {elapsed}ms"
                                  + (string.IsNullOrWhiteSpace(text) ? string.Empty : "  " + text));
        }

        if (count == 0)
        {
            Console.Out.WriteLine("  （还没有记录）");
        }

        return ExitOk;
    }

    private static bool TryReadAuditLine(string? json, out string at, out string caller, out string command,
        out bool ok, out string? text, out long elapsed)
    {
        at = string.Empty;
        caller = string.Empty;
        command = string.Empty;
        ok = true;
        text = null;
        elapsed = 0;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            at = Text(root, "at") ?? string.Empty;
            caller = Text(root, "caller") ?? "匿名调用方";
            command = Text(root, "command") ?? string.Empty;
            ok = Bool(root, "ok");
            text = Text(root, "message");
            elapsed = root.TryGetProperty("elapsedMs", out var ms) && ms.ValueKind == JsonValueKind.Number
                ? ms.GetInt64()
                : 0;
            return command.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void PrintStatus(JsonElement root)
    {
        Console.Out.WriteLine($"状态      {StateText(Text(root, "state"))}");
        Console.Out.WriteLine($"会话      {Text(root, "childSessionId")}");
        Console.Out.WriteLine($"输入屏蔽  {(Bool(root, "inputBlocked") ? "开" : "关")}");
        Console.Out.WriteLine($"观看模式  {(Bool(root, "watchMode") ? "开" : "关")}");

        var owner = Text(root, "owner");
        if (owner == "human")
        {
            var until = root.TryGetProperty("ownerUntilUnixMs", out var untilValue)
                        && untilValue.ValueKind == JsonValueKind.Number
                ? untilValue.GetInt64()
                : 0;
            var left = until > 0
                ? Math.Max(0, (until - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000)
                : 0;
            var reason = Text(root, "ownerReason");
            Console.Out.WriteLine($"控制权    人在操作，还剩 {left} 秒自动交回"
                                  + (string.IsNullOrWhiteSpace(reason) ? string.Empty : $"（{reason}）"));
        }

        if (root.TryGetProperty("queuedCommands", out var queued) && queued.ValueKind == JsonValueKind.Number
            && queued.GetInt32() > 0)
        {
            Console.Out.WriteLine($"排队      {queued.GetInt32()} 个操作正在等前面的做完");
        }

        var client = Text(root, "clientName");
        if (!string.IsNullOrWhiteSpace(client))
        {
            Console.Out.WriteLine($"调用方    {client}");
        }

        var action = Text(root, "lastAction");
        if (!string.IsNullOrWhiteSpace(action))
        {
            Console.Out.WriteLine($"最近动作  {CommandText.Describe(action)}");
        }

        var error = Text(root, "lastError");
        if (!string.IsNullOrWhiteSpace(error))
        {
            Console.Out.WriteLine($"错误      {error}");
        }
    }

    private static string StateText(string state) => state switch
    {
        "Idle" => "空闲（会话还没建）",
        "Enabling" => "正在开启子会话支持",
        "Connecting" => "正在连接",
        "WaitingForSession" => "等待系统注册会话",
        "Ready" => "会话已就绪",
        "Launching" => "正在启动 Agent",
        "Running" => "Agent 运行中",
        "LoggedOff" => "已注销",
        "Failed" => "失败",
        _ => state,
    };

    private static bool ReadOk(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return !document.RootElement.TryGetProperty("ok", out var ok)
                   || ok.ValueKind != JsonValueKind.False;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Null => string.Empty,
            _ => value.ToString(),
        };
    }

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static void PrintHelp()
    {
        Console.Out.WriteLine("""
agentdesk-cli —— 在 AgentDesk 的子会话里点击、输入、截屏

用法
  agentdesk-cli <命令> [参数] [--client "谁在用"] [--json]

  --client 报名字。不写也行：会看环境变量指纹和父进程名自动认；
  实在认不出来，动手的命令不会执行（退出码 4），免得控制台顶部显示一串没意义的字。
  看看现在被认成谁：agentdesk-cli whoami

命令
  status                              看会话与 Agent 状态
  whoami                              看这次调用被认成谁、凭什么
  capture [--out 路径] [--max-width N] 抓一张子会话画面，输出图片路径（默认缩到 1280 宽）
  click  --x N --y N [--button left|right|middle] [--clicks 2]
  rightclick --x N --y N             等于 click --button right
  doubleclick --x N --y N            等于 click --clicks 2
  drag   --from "x,y" --to "x,y" [--button left] [--steps 24]
                                      按住拖过去，中间分步走（一步到底很多程序不认）
  move   --x N --y N
  wheel  --x N --y N [--delta 120]    正数向上、负数向下
  type   --text "…"                   文本也可以从标准输入管进来
  key    --keys "Ctrl+S"
  clipboard [--set "…"]               不带 --set 是读，带了是写
  push   --from "本地路径" [--to "目标路径"]
                                      把文件放进子会话能访问的位置（默认 %TEMP%），输出目标全路径
  windows                             列出子会话的顶层窗口
  uia    [--window "标题"] [--depth 5] [--max 200]
                                      导出控件树（名字、矩形、能不能点），比截图省得多
  wait   --window "标题" | --gone "标题" | --state Running | --stable
                                      等条件成立，而不是盲等 sleep（--timeout 30 --interval 400）
  diff   [--since 基准.png] [--out 当前.png] [--threshold 8]
                                      抓图；给了基准就比出变化比例和变化区域
  shell  --path notepad.exe [--args "…"] [--wait 3000]
                                      不带 --wait 只报 pid；带 --wait 等它退出，回退出码和输出
  start                               让后台服务建一个新会话
  logoff                              注销当前会话
  shutdown                            让后台服务退出（会先注销）
  watch  [--off]                      开/关观看模式（只读，键鼠进不去）
  takeover [--for 120] [--reason "…"] 把控制权交给人工 N 秒，到点自动交回
  takeover --release                  立刻交回给 agent
  audit  [--tail 20]                  看最近谁做了什么（审计日志）
  block  [--off]                      开/关输入屏蔽（挡本机键鼠进子会话）
  prompt                              打印给 AI 的整段接入说明（贴给别人用）
  env                                 环境自检

危险动作
  logoff / shutdown / push 到系统目录 / 跑 .ps1 .bat .cmd .vbs .js .hta .msi .reg
  默认拒绝。确认要执行就加 --allow-dangerous（会写进审计日志）。

坐标
  --x / --y 是子会话桌面上的像素坐标，左上角为 0,0。
  先用 capture 抓一张图，量好位置再点。

退出码
  0 成功 / 1 失败 / 2 用法错误 / 3 后台服务没运行 / 4 没报名字

署名
  --client "Claude Code"              只对这一次有效
  $env:AGENTDESK_CLIENT="Claude Code" 设一次，之后所有调用都算这个
  --anonymous                         明确不署名（显示成"匿名调用方"）
""");
    }
}

/// <summary>够用就好的参数解析：位置参数一个（命令），其余都是 --名字 值。</summary>
internal sealed class CommandLine
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);

    public string? Command { get; private set; }

    public static CommandLine Parse(string[] args)
    {
        var line = new CommandLine();
        for (var index = 0; index < args.Length; index++)
        {
            var token = args[index];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                line.Command ??= token;
                continue;
            }

            var name = token[2..];
            string? value = null;

            var equals = name.IndexOf('=');
            if (equals > 0)
            {
                value = name[(equals + 1)..];
                name = name[..equals];
            }
            else if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++index];
            }

            line._options[name] = value;
        }

        return line;
    }

    public bool Has(string name) => _options.ContainsKey(name);

    public string? Get(string name) =>
        _options.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : null;

    public int GetInt(string name, int fallback) =>
        _options.TryGetValue(name, out var value)
        && int.TryParse(value, System.Globalization.NumberStyles.Integer, null, out var parsed)
            ? parsed
            : fallback;
}
