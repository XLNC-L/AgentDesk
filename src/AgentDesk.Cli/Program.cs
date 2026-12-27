using System.Diagnostics;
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

    /// <summary>
    /// 只看不动的命令：不需要报名字，因为不会在画面旁留下"谁在操作"。
    /// 截图 / 标注 / 对比也算：只是往本地写文件，不改桌面状态。
    /// </summary>
    private static readonly HashSet<string> ReadOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "windows", "uia", "wait", "env", "whoami", "help", "audit", "prompt", "ps",
        "capture", "annotated", "diff", "ensure",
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

        // --anonymous 是"我就想匿名"的明确表态，压过一切自动识别：
        // 原来它排在父进程链后面，被指纹认成 DeepSeek 时根本轮不到它生效。
        var identity = line.Has("anonymous")
            ? new ClientDetector.Identity(ClientDetector.AnonymousName, "命令行 --anonymous（明确不署名）")
            : ClientDetector.Identify(line.Get("client"));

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

        if (string.Equals(line.Command, "ensure", StringComparison.OrdinalIgnoreCase))
        {
            return RunEnsure(line, caller);
        }

        if (string.Equals(line.Command, "record", StringComparison.OrdinalIgnoreCase))
        {
            return RunRecord(line, caller);
        }

        if (string.Equals(line.Command, "replay", StringComparison.OrdinalIgnoreCase))
        {
            return RunReplay(line, caller);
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
            // 会话重建时控制台会重启 Host，端点文件会有一两秒的空档——
            // 这时候直接判"没在运行"会让正在跑的 agent 以为后台塌了，所以先等一小会儿。
            // 等不到就自己去拉：借登录任务静默起来，agent 不必等人来点"启动并连接"。
            if (!WakeHost(15000))
            {
                Console.Error.WriteLine("后台服务没在运行（端点文件可能是旧的）。");
                Console.Error.WriteLine("机器上也没有可用的开机任务（设置里「登录时自动在后台启动」是关的？），"
                    + "先在控制台里点「启动并连接」，或者在设置里把后台常驻打开。");
                return ExitNoHost;
            }

            raw = new IpcClient { ClientName = client }.SendRaw(command, payload);
        }
        catch (InvalidOperationException ex)
        {
            // Host 没起来时这里是唯一会抛 InvalidOperationException 的地方（端点文件不存在）。
            // 别急着报错：先借登录任务把它静默拉起来，这条命令原样再走一次。
            if (!WakeHost(15000))
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine("后台服务没在运行，也没能自己拉起来：检查设置里「登录时自动在后台启动」是不是关着。");
                return ExitNoHost;
            }

            try
            {
                raw = new IpcClient { ClientName = client }.SendRaw(command, payload);
            }
            catch (Exception retry)
            {
                Console.Error.WriteLine("后台服务刚拉起来，但这条命令没接上：" + retry.Message);
                return ExitNoHost;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("调用失败：" + ex.Message);
            return ExitFailed;
        }

        // find --click：认字和点击合并成一步，agent 不必先取坐标再拼第二条命令。
        if (line.Command == "find" && line.Has("click"))
        {
            return ClickFoundText(raw, line, client, identity);
        }

        return Report(line, command, raw, identity);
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
                if (line.Has("annotated") || line.Has("annotate"))
                {
                    return (Commands.AgentCaptureAnnotated, new
                    {
                        path,
                        maxWidth,
                        window = line.Get("window"),
                        limit = line.GetInt("limit", 24),
                    }, null);
                }

                return (Commands.AgentCapture, new
                {
                    path,
                    maxWidth,
                    rect = ParseRect(line.Get("rect")),
                }, null);
            }

            case "annotated":
            {
                // capture --annotated 的短名字：agent 想"看看能点哪儿"时少打几个字。
                return (Commands.AgentCaptureAnnotated, new
                {
                    path = line.Get("out") ?? line.Get("path"),
                    maxWidth = line.Has("max-width") ? line.GetInt("max-width", 0) : 1280,
                    window = line.Get("window"),
                    limit = line.GetInt("limit", 24),
                }, null);
            }

            case "ocr":
            {
                // 自绘界面（QQ NT、Electron、游戏面板）UIA 里什么都没有，只能认屏幕上的字。
                // 给了 --find 就只回命中位置，直接拿去 click。
                return (Commands.AgentOcr, new
                {
                    path = line.Get("out") ?? line.Get("path"),
                    find = line.Get("find") ?? line.Get("text"),
                    window = line.Get("window"),
                    pid = line.Has("pid") ? line.GetInt("pid", 0) : 0,
                    maxWidth = line.Has("max-width") ? line.GetInt("max-width", 0) : 1600,
                    annotate = !line.Has("no-annotate"),
                }, null);
            }

            case "find":
            {
                // find = ocr --find 的短名字：一条命令拿到"文字在桌面的哪个点"。
                var needle = line.Get("text") ?? line.Get("find");
                if (string.IsNullOrWhiteSpace(needle))
                {
                    return (null, null, "find 需要 --text \"要找的字\"");
                }

                return (Commands.AgentOcr, new
                {
                    path = line.Get("out") ?? line.Get("path"),
                    find = needle,
                    window = line.Get("window"),
                    pid = line.Has("pid") ? line.GetInt("pid", 0) : 0,
                    maxWidth = line.Has("max-width") ? line.GetInt("max-width", 0) : 1600,
                    annotate = !line.Has("no-annotate"),
                }, null);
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
                    verifyMs = line.Has("verify") ? line.GetInt("verify-ms", 1500) : 0,
                }, null);

            case "uia-click":
            {
                var name = line.Get("name") ?? line.Get("text");
                var id = line.Get("automation-id") ?? line.Get("id");
                if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(id))
                {
                    return (null, null, "uia-click 需要 --name \"保存\" 或 --automation-id \"saveButton\"");
                }

                return (Commands.AgentUiaClick, new
                {
                    name,
                    automationId = id,
                    window = line.Get("window"),
                    type = line.Get("type"),
                    index = line.GetInt("index", 0),
                    action = line.Get("action") ?? "auto",
                }, null);
            }

            case "uia-set":
            {
                var setName = line.Get("name") ?? line.Get("text");
                var setId = line.Get("automation-id") ?? line.Get("automationId") ?? line.Get("id");
                if (string.IsNullOrWhiteSpace(setName) && string.IsNullOrWhiteSpace(setId))
                {
                    return (null, null, "uia-set 至少要给 --name \"用户名\" 或 --automation-id \"id\"");
                }

                var collapse = line.Has("collapse");
                return (Commands.AgentUiaSet, new
                {
                    name = setName,
                    automationId = setId,
                    window = line.Get("window"),
                    type = line.Get("type"),
                    index = line.GetInt("index", 0),
                    value = line.Get("value"),
                    range = line.Get("range"),
                    toggle = line.Get("toggle"),
                    expand = collapse ? "collapse" : line.Has("expand") ? "expand" : null,
                    scrollIntoView = line.Has("scroll-into-view"),
                }, null);
            }

            case "job":
            {
                var sub = (line.SubCommand ?? "list").ToLowerInvariant();
                if (sub is "list" or "ls" or "status")
                {
                    return (Commands.AgentJobList, new { }, null);
                }

                if (sub is "run" or "start")
                {
                    var jobPath = line.Get("path");
                    if (string.IsNullOrWhiteSpace(jobPath))
                    {
                        return (null, null, "job run 需要 --path，比如 --path cmd.exe --args \"/c dir\"");
                    }

                    return (Commands.AgentJobRun, new
                    {
                        path = jobPath,
                        args = line.Get("args") ?? line.Get("arguments"),
                        timeout = line.GetInt("timeout", 0),
                    }, null);
                }

                if (sub is "output" or "log" or "tail")
                {
                    var outputId = line.GetInt("id", 0);
                    if (outputId <= 0)
                    {
                        return (null, null, "job output 需要 --id N（job list 里的第一列）");
                    }

                    return (Commands.AgentJobOutput, new
                    {
                        id = outputId,
                        offset = line.GetInt("offset", 0),
                        tail = line.GetInt("tail", 8000),
                    }, null);
                }

                if (sub is "cancel" or "stop" or "kill")
                {
                    var cancelId = line.GetInt("id", 0);
                    if (cancelId <= 0)
                    {
                        return (null, null, "job cancel 需要 --id N");
                    }

                    return (Commands.AgentJobCancel, new { id = cancelId }, null);
                }

                return (null, null, $"job 的子命令只有 run / list / output / cancel，收到的是「{sub}」");
            }

            case "display":
            {
                return (Commands.AgentDisplay, new
                {
                    width = line.GetInt("width", 0),
                    height = line.GetInt("height", 0),
                    bits = line.GetInt("bits", 0),
                    hz = line.GetInt("hz", 0),
                    reset = line.Has("reset"),
                }, null);
            }

            case "pull":
            {
                var from = line.Get("from") ?? line.Get("file") ?? line.Get("path");
                if (string.IsNullOrWhiteSpace(from))
                {
                    return (null, null, "pull 需要 --from \"子会话里的文件路径\"");
                }

                return (Commands.PullFile, new
                {
                    from,
                    to = line.Get("to"),
                    allowDangerous = line.Has("allow-dangerous"),
                }, null);
            }

            case "window":
            {
                var action = line.Get("action") ?? "activate";
                var title = line.Get("title") ?? line.Get("window");
                if (string.IsNullOrWhiteSpace(title) && !line.Has("handle"))
                {
                    return (null, null, "window 需要 --title \"记事本\"（或 --handle 数字）");
                }

                return (Commands.AgentWindow, new
                {
                    title,
                    handle = ParseHandle(line.Get("handle")),
                    action,
                    x = line.GetInt("x", 0),
                    y = line.GetInt("y", 0),
                    width = line.GetInt("width", 0),
                    height = line.GetInt("height", 0),
                    force = line.Has("force"),
                }, null);
            }

            case "keep-awake":
                return (Commands.AgentKeepAwake, new
                {
                    enabled = !line.Has("off"),
                    seconds = line.GetInt("for", 0),
                }, null);

            case "pointer":
            {
                // 只影响画面上那个"agent 鼠标"的大小/开关，不碰输入。
                var size = line.GetInt("size", 0);
                return (Commands.Pointer, new
                {
                    size = size > 0 ? size : (int?)null,
                    enabled = line.Has("off") ? (bool?)false : line.Has("on") ? true : null,
                }, null);
            }

            case "watchdog":
                return (Commands.Watchdog, new
                {
                    enabled = !line.Has("off"),
                    idleSeconds = line.GetInt("idle", 180),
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

                return (Commands.AgentType, new
                {
                    text,
                    secret = line.Has("secret"),
                }, null);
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

            case "ps":
                return (Commands.AgentPs, new { name = line.Get("name") }, null);

            case "kill":
            {
                var killPid = line.Has("pid") ? line.GetInt("pid", 0) : 0;
                var killName = line.Get("name");
                if (killPid <= 0 && string.IsNullOrWhiteSpace(killName))
                {
                    return (null, null, "kill 需要 --pid N，或 --name 进程名（可加 --all 一次全结束）");
                }

                return (Commands.AgentKill, new
                {
                    pid = killPid,
                    name = killName,
                    all = line.Has("all"),
                    force = line.Has("force"),
                    tree = line.Has("tree"),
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

            case "occupant":
            {
                // 不带 --kick 只报谁占着子会话；带了就结束它再让人重连。
                if (line.Has("kick"))
                {
                    return (Commands.KickOccupant, new { pid = line.GetInt("kick", 0) }, null);
                }

                return (Commands.Occupant, new { }, null);
            }

            case "takeover":
            {
                // 第二个位置参数是 report 就查历史：takeover report [--id xxx] [--limit N]
                var isReport = string.Equals(line.SubCommand, "report", StringComparison.OrdinalIgnoreCase)
                               || line.Has("report");
                var released = line.Has("release") || line.Has("off");
                return (Commands.Takeover, new
                {
                    action = isReport ? "report" : null,
                    id = line.Get("id"),
                    limit = line.Has("limit") ? line.GetInt("limit", 20) : 20,
                    released,
                    seconds = line.Has("for") ? line.GetInt("for", 120) : 120,
                    reason = line.Get("reason"),
                }, null);
            }

            case "lease":
            {
                // 默认就是"租下来"；--status / --renew / --release 三种改语义。
                var action =
                    line.Has("status") || line.Has("who") ? "status" :
                    line.Has("release") || line.Has("off") ? "release" :
                    line.Has("renew") ? "renew" :
                    "acquire";
                // 只有 acquire 带默认 120；renew / release / status 不写 --ttl 时干脆不传这个字段，
                // 让 Host 沿用上一次的 TTL。以前这里硬塞 120，`--ttl 60` 续一下就被改成 120。
                var leasePayload = new Dictionary<string, object?>
                {
                    ["action"] = action,
                    ["reason"] = line.Get("reason"),
                };
                if (line.Has("ttl"))
                {
                    leasePayload["ttl"] = line.GetInt("ttl", 120);
                }
                else if (action == "acquire")
                {
                    leasePayload["ttl"] = 120;
                }

                return (Commands.Lease, leasePayload, null);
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
        // 等控件出现/消失：交给 Agent 内部轮询，一次往返。比在 CLI 里反复拉整棵控件树快得多。
        var wantUia = line.Get("uia");
        var wantUiaId = line.Get("automation-id") ?? line.Get("id");
        if (wantUia is not null || wantUiaId is not null)
        {
            if (!WakeHost(15000))
            {
                Console.Error.WriteLine("后台服务没在运行（端点文件可能是旧的）。");
                return ExitNoHost;
            }

            var uiaTimeout = Math.Max(1, line.GetInt("timeout", 20));
            var raw = new IpcClient { ClientName = client }.SendRaw(Commands.AgentWaitUia, new
            {
                name = wantUia,
                automationId = wantUiaId,
                window = line.Get("window"),
                type = line.Get("type"),
                timeoutMs = uiaTimeout * 1000,
                intervalMs = line.GetInt("interval", 250),
                disappear = line.Has("gone") || line.Has("off"),
            });

            using var document = JsonDocument.Parse(raw);
            var ok = ReadOk(raw);
            var message = Text(document.RootElement, "message");
            if (ok)
            {
                Console.Out.WriteLine(string.IsNullOrWhiteSpace(message) ? "控件到位了" : message);
                return ExitOk;
            }

            Console.Error.WriteLine(string.IsNullOrWhiteSpace(message) ? "没等到控件" : message);
            return ExitFailed;
        }

        var wantWindow = line.Get("window");
        var wantGone = line.Get("gone");
        var wantState = line.Get("state");
        var wantStable = line.Has("stable");

        if (wantWindow is null && wantGone is null && wantState is null && !wantStable)
        {
            Console.Error.WriteLine("wait 至少要给一个条件：");
            Console.Error.WriteLine("  --uia \"保存\"          等这个控件出现（按 UIA 名字，比坐标稳）");
            Console.Error.WriteLine("  --uia \"保存\" --gone   等这个控件消失");
            Console.Error.WriteLine("  --automation-id save  按自动化 id 等");
            Console.Error.WriteLine("  --window \"记事本\"     等这个窗口出现");
            Console.Error.WriteLine("  --gone \"记事本\"       等这个窗口消失");
            Console.Error.WriteLine("  --state Running       等会话状态变成这个值");
            Console.Error.WriteLine("  --stable              等画面不再变化（连续两次抓图完全一致）");
            Console.Error.WriteLine("可加 --timeout 30 --interval 400");
            return ExitUsage;
        }

        var timeout = Math.Max(1, line.GetInt("timeout", 30));
        var interval = Math.Max(100, line.GetInt("interval", 400));
        var deadline = DateTime.UtcNow.AddSeconds(timeout);

        IpcClient Ipc() => new() { ClientName = client };

        if (!WakeHost(15000))
        {
            Console.Error.WriteLine("后台服务没在运行（端点文件可能是旧的）。");
            return ExitNoHost;
        }

        var previousShot = string.Empty;
        byte[]? previousPrint = null;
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
                    // 整张 JPEG 的字节哈希永远变（任务栏时钟、光标闪烁），改成比 64×36 灰度指纹。
                    var shot = Path.Combine(Path.GetTempPath(), $"agentdesk-wait-{Environment.ProcessId}.jpg");
                    var raw = Ipc().SendRaw(Commands.AgentCapture, new { path = shot, maxWidth = 640, fingerprint = true });
                    var print = FingerprintOf(raw);
                    if (print is not null)
                    {
                        if (previousPrint is not null && SamePicture(previousPrint, print))
                        {
                            stableHits++;
                            if (stableHits >= 2)
                            {
                                return Waited("画面稳定了", "指纹一致", started);
                            }
                        }
                        else
                        {
                            stableHits = 0;
                        }

                        previousPrint = print;
                    }
                    else if (ReadOk(raw) && File.Exists(shot))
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

    /// <summary>从 capture 回执里取 64×36 灰度指纹（base64）。老 Agent 不给就返回 null。</summary>
    private static byte[]? FingerprintOf(string response)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            if (!document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("fingerprint", out var print)
                || print.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var encoded = print.GetString();
            return string.IsNullOrWhiteSpace(encoded) ? null : Convert.FromBase64String(encoded);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>变了不到 3% 的格子就视为同一画面（时钟、光标到不了这个量）。</summary>
    private static bool SamePicture(byte[] left, byte[] right)
    {
        return Fingerprint.Same(left, right);
    }

    private static int Waited(string what, string detail, DateTime started)    {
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
    /// <summary>
    /// 幂等"确保就绪"：Host 在跑、会话在、Agent 已连。已经好了就立刻返回，
    /// 没起会话就请求重建，然后等到超时。给 agent 的第一步用，省得自己写三段判断。
    /// </summary>
    /// <summary>
    /// 等后台服务可用，最多等 <paramref name="milliseconds"/> 毫秒。
    /// 会话重建会重启 Host，端点文件有一两秒空档，直接判"没在运行"是误报。
    /// </summary>
    private static bool WaitHost(int milliseconds)
    {
        if (IpcClient.IsHostRunning())
        {
            return true;
        }

        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(150);
            if (IpcClient.IsHostRunning())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 后台服务没跑的时候自己去拉一把，别让 agent 卡在"得有人先去控制台点一下启动"。
    /// <para>
    /// 借的是设置里已经注册好的登录任务：任务本身就是最高权限，<c>schtasks /Run</c> 不弹 UAC，
    /// 所以整个过程不用人守着屏幕。优先后台常驻形态（窗口摆在屏幕外、只留托盘）；
    /// 机器上只有「永久管理员权限」那个任务时也能用，代价是会露出一扇控制台窗口——能用总比不能用强。
    /// </para>
    /// </summary>
    private static bool WakeHost(int waitMs)
    {
        if (IpcClient.IsHostRunning())
        {
            return true;
        }

        (string Name, string Note)[] tasks =
        {
            ("AgentDesk-Background", "已用「后台常驻」任务静默拉起（不显示窗口）"),
            ("AgentDesk-Elevated", "没有后台常驻任务，改用「永久管理员权限」任务拉起（会显示控制台窗口）"),
        };

        foreach (var (name, note) in tasks)
        {
            if (!RunScheduledTask(name))
            {
                continue;
            }

            Console.Error.WriteLine("后台服务没在运行：" + note + "，等它就绪…");
            if (WaitHost(waitMs))
            {
                return true;
            }
        }

        return IpcClient.IsHostRunning();
    }

    /// <summary>
    /// <c>schtasks /Run</c> 一个已注册的任务（任务自己带最高权限，不弹 UAC）。
    /// 没这个任务、或者任务跑不起来，都返回 false，交给下一个候选。
    /// </summary>
    private static bool RunScheduledTask(string taskName)
    {
        try
        {
            var info = new ProcessStartInfo("schtasks.exe", $"/Run /TN \"{taskName}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = Process.Start(info);
            if (process is null)
            {
                return false;
            }

            // 输出很小，读完再等退出：不读会把管道塞满，进程卡在写里。
            _ = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(4000))
            {
                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>这条异常是"Host 正在重启/已退出"，不是命令本身出错——等一会儿再看。</summary>
    private static bool IsHostRestarting(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                return true;
            }

            if (e.Message.Contains("Host 未运行", StringComparison.Ordinal)
                || e.Message.Contains("端点文件", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static int RunEnsure(CommandLine line, string client)    {
        var timeout = Math.Max(5, line.GetInt("timeout", 40));
        var started = DateTime.UtcNow;
        var deadline = started.AddSeconds(timeout);

        if (!WaitHost(2500) && !WakeHost(25000))
        {
            Console.Error.WriteLine("后台服务没在运行，而且没能自己拉起来。");
            Console.Error.WriteLine("机器上没有可用的开机任务（设置里「登录时自动在后台启动」是关的？），"
                + "先在控制台里点「启动并连接」，或者在设置里把后台常驻打开。");
            return ExitNoHost;
        }

        var askedStart = false;
        var lastState = "?";
        var hostGoneSince = DateTime.MinValue;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var ipc = new IpcClient { ClientName = client };
                using var status = JsonDocument.Parse(ipc.SendRaw(Commands.Status, null));
                hostGoneSince = DateTime.MinValue;
                lastState = Text(status.RootElement, "state");

                if (string.Equals(lastState, "Running", StringComparison.OrdinalIgnoreCase))
                {
                    using var agent = JsonDocument.Parse(ipc.SendRaw(Commands.AgentStatus, null));
                    var connected = agent.RootElement.TryGetProperty("connected", out var value)
                                    && value.ValueKind == JsonValueKind.True;
                    if (connected)
                    {
                        Console.Out.WriteLine(
                            $"就绪：会话 {lastState}，Agent 已连上（{(DateTime.UtcNow - started).TotalSeconds:0.#} 秒）。可以开始下令了。");
                        return ExitOk;
                    }
                }
                else if (!askedStart)
                {
                    askedStart = true;
                    using var reply = JsonDocument.Parse(ipc.SendRaw(Commands.Start, null));
                    var ok = reply.RootElement.TryGetProperty("ok", out var okValue)
                             && okValue.ValueKind == JsonValueKind.True;
                    var message = Text(reply.RootElement, "message");

                    // 控制台不在时 start 会直接失败：没人接的挂号只会白等，赶紧收手。
                    if (!ok)
                    {
                        Console.Error.WriteLine("没法自己建会话：" + message);
                        return ExitFailed;
                    }

                    Console.Out.WriteLine($"会话当前是 {lastState}：{message}");
                }
            }
            catch (Exception ex) when (IsHostRestarting(ex))
            {
                // 建会话时控制台会重启 Host：端点文件有一两秒空档，
                // 这时候判失败是误报，接着等就是了（超过 10 秒才算真出问题）。
                if (hostGoneSince == DateTime.MinValue)
                {
                    hostGoneSince = DateTime.UtcNow;
                    Console.Out.WriteLine("后台服务正在重启（端点文件暂时没有），接着等…");
                }
                else if ((DateTime.UtcNow - hostGoneSince).TotalSeconds > 10)
                {
                    Console.Error.WriteLine("后台服务重启后一直没回来，停了。");
                    return ExitNoHost;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("等待中出错：" + ex.Message);
                return ExitFailed;
            }

            Thread.Sleep(1200);
        }

        Console.Error.WriteLine($"等了 {timeout} 秒还没就绪（会话 {lastState}）。");
        Console.Error.WriteLine("用 status 看缺哪一环：Host 没起 → 控制台点启动；会话起不来 → 看环境自检。");
        return ExitFailed;
    }

    /// <summary>
    /// 录制：从标准输入读一条条命令（不带 agentdesk-cli 前缀），逐条执行并记下结果。
    /// <para>
    /// 用法：<c>"click --x 100 --y 200" | agentdesk-cli record --out task.json</c>
    /// 或者先在编辑器里写好一串再管进来。只记成功的步骤，失败当场报出来。
    /// </para>
    /// </summary>
    private static int RunRecord(CommandLine line, string client)
    {
        var outPath = line.Get("out");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("record 需要 --out task.json");
            return ExitUsage;
        }

        var steps = new List<object>();
        var failed = 0;
        string? text;
        while ((text = Console.In.ReadLine()) is not null)
        {
            var one = text.Trim().TrimStart('\uFEFF').Trim();
            if (one.Length == 0 || one.StartsWith('#'))
            {
                continue;
            }

            var (ok, message) = SendOne(CommandLine.Parse(Tokenize(one).ToArray()), client);
            steps.Add(new { command = one, ok, message });
            Console.Out.WriteLine($"{(ok ? "✓" : "✗")} {one} —— {message}");
            if (!ok)
            {
                failed++;
                if (line.Has("stop-on-error"))
                {
                    break;
                }
            }
        }

        var payload = new
        {
            createdAt = DateTime.Now.ToString("O"),
            client,
            steps,
        };
        var folder = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        File.WriteAllText(Path.GetFullPath(outPath),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        Console.Out.WriteLine($"已记录 {steps.Count} 步（{failed} 步失败）→ {Path.GetFullPath(outPath)}");
        return failed == 0 ? ExitOk : ExitFailed;
    }

    /// <summary>回放：把 record 出来的 task.json 从头再跑一遍，默认遇错就停。</summary>
    private static int RunReplay(CommandLine line, string client)
    {
        var inPath = line.Get("in") ?? line.Get("file");
        if (string.IsNullOrWhiteSpace(inPath) || !File.Exists(inPath))
        {
            Console.Error.WriteLine("replay 需要 --in task.json（文件不存在）");
            return ExitUsage;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(inPath));
        if (!document.RootElement.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
        {
            Console.Error.WriteLine("这个文件里没有 steps，不是 record 出来的任务。");
            return ExitUsage;
        }

        var total = steps.GetArrayLength();
        var index = 0;
        foreach (var step in steps.EnumerateArray())
        {
            index++;
            var text = step.TryGetProperty("command", out var command) ? command.GetString() : null;
            // 录进文件里的命令可能带着 UTF-8 BOM（用记事本/旧 PowerShell 存的任务文件常见），
            // 不剥掉的话第一条会被读成"﻿status"，直接报不认识。
            text = text?.Trim().TrimStart('\uFEFF').Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var (ok, message) = SendOne(CommandLine.Parse(Tokenize(text).ToArray()), client);
            Console.Out.WriteLine($"[{index}/{total}] {(ok ? "✓" : "✗")} {text} —— {message}");
            if (!ok && !line.Has("continue-on-error"))
            {
                Console.Error.WriteLine($"第 {index} 步失败，停下（要跑完加 --continue-on-error）。");
                return ExitFailed;
            }
        }

        Console.Out.WriteLine($"回放完成：{total} 步");
        return ExitOk;
    }

    /// <summary>把一条命令行发出去，返回 (成功, 说明)。record / replay 共用。</summary>
    private static (bool Ok, string Message) SendOne(CommandLine line, string client)
    {
        var (command, payload, error) = Build(line);
        if (command is null)
        {
            return (false, error ?? "参数不对");
        }

        try
        {
            var raw = new IpcClient { ClientName = client }.SendRaw(command, payload);
            using var document = JsonDocument.Parse(raw);
            var ok = ReadOk(raw);
            var message = Text(document.RootElement, "message");
            return (ok, string.IsNullOrWhiteSpace(message) ? (ok ? "完成" : "失败") : message);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>够用的分词：空格分隔，双引号里的空格不切。</summary>
    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var character in text)
        {
            if (character == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (character == ' ' && !quoted)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    /// <summary>
    /// --handle 既能写十进制（windows 里抄的）也能写十六进制（window 回执里 0x1034E 那种）。
    /// 混着写认不出来时返回 0，由 Agent 侧统一报"没找到窗口"。
    /// </summary>
    private static long ParseHandle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        var text = raw.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, null, out var hex))
        {
            return hex;
        }

        return long.TryParse(text, out var value) ? value : 0;
    }

    /// <summary>--rect "x,y,w,h" → 给 Agent 的矩形对象。</summary>
    private static object? ParseRect(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = raw.Split([',', 'x', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4
            || !int.TryParse(parts[0], out var x)
            || !int.TryParse(parts[1], out var y)
            || !int.TryParse(parts[2], out var width)
            || !int.TryParse(parts[3], out var height)
            || width <= 0 || height <= 0)
        {
            return null;
        }

        return new { x, y, w = width, h = height };
    }

    private static int RunDiff(CommandLine line, string client)
    {
        var since = line.Get("since");
        var threshold = Math.Max(0, line.GetInt("threshold", 8));
        var currentPath = line.Get("out")
                          ?? Path.Combine(Path.GetTempPath(), $"agentdesk-diff-{DateTime.Now:HHmmss}.png");
        var maxWidth = line.Has("max-width") ? line.GetInt("max-width", 0) : 0;

        if (!WakeHost(15000))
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
        var who = line.Has("anonymous")
            ? new ClientDetector.Identity(ClientDetector.AnonymousName, "命令行 --anonymous（明确不署名）")
            : ClientDetector.Identify(line.Get("client"));
        if (who.Name is null)
        {
            Console.Out.WriteLine("调用方  认不出来（没有 --client、没有 AGENTDESK_CLIENT，父进程链里也没有认识的 agent）");
            Console.Out.WriteLine("动手的命令会被拒绝；报个名字就能过，或者加 --anonymous 明确不署名。");
            return;
        }

        Console.Out.WriteLine($"调用方  {who.Name}（{who.Source}）");
    }

    /// <summary>
    /// find --click：按 ocr 的回执取第一条命中，再发一次 click。
    /// 两步都走 IPC，审计里能看见"谁点了哪个位置"，跟手动点一样留痕。
    /// </summary>
    private static int ClickFoundText(string ocrRaw, CommandLine line, string client, ClientDetector.Identity identity)
    {
        int x, y;
        string found, shown, windowTitle;
        var approximate = false;
        var foreground = true;

        try
        {
            using var document = JsonDocument.Parse(ocrRaw);
            var root = document.RootElement;

            if (!ReadOk(ocrRaw))
            {
                Console.Out.WriteLine(root.TryGetProperty("message", out var failed) ? failed.GetString() : "没认出文字。");
                Console.Error.WriteLine("没点：先把要找的字找出来。");
                return ExitFailed;
            }

            if (!TryReadFirstMatch(root, out x, out y, out found, out shown, out approximate, out windowTitle, out foreground))
            {
                Console.Error.WriteLine("没点：这屏上没认出要点的字。");
                return ExitFailed;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("OCR 回执看不懂：" + ex.Message);
            return ExitFailed;
        }

        // 目标窗口不在前台时，认出来的坐标其实属于压在上面的那个窗口：
        // 这一下点下去会落到别人身上（比如点「文件」点开了另一程序的菜单）。
        if (!foreground)
        {
            if (line.Has("auto-activate") && !string.IsNullOrWhiteSpace(windowTitle))
            {
                Console.Out.WriteLine($"「{windowTitle}」不在前台，先切过去再认一遍。");
                if (!TrySend(client, Commands.AgentWindow, new
                    {
                        title = windowTitle,
                        handle = 0L,
                        action = "activate",
                        x = 0,
                        y = 0,
                        width = 0,
                        height = 0,
                    }, out var activateRaw, out var activateError))
                {
                    Console.Error.WriteLine("切前台失败：" + activateError);
                    return ExitFailed;
                }

                if (!ReadOk(activateRaw))
                {
                    Console.Error.WriteLine("切不过去：" + FirstMessage(activateRaw));
                    return ExitFailed;
                }

                // 切窗口有动画，等它落定再认，否则还是抓到旧画面。
                Thread.Sleep(350);

                var rebuild = Build(line);
                if (rebuild.Command is null || rebuild.Payload is null)
                {
                    Console.Error.WriteLine("重新认字失败：" + (rebuild.Error ?? "参数不对"));
                    return ExitFailed;
                }

                if (!TrySend(client, rebuild.Command, rebuild.Payload, out var retryRaw, out var retryError))
                {
                    Console.Error.WriteLine("重新认字失败：" + retryError);
                    return ExitFailed;
                }

                try
                {
                    using var retry = JsonDocument.Parse(retryRaw);
                    if (!ReadOk(retryRaw)
                        || !TryReadFirstMatch(retry.RootElement, out x, out y, out found, out shown,
                            out approximate, out windowTitle, out foreground)
                        || !foreground)
                    {
                        Console.Error.WriteLine("切过去之后还是没认到："
                                                + (ReadOk(retryRaw) ? "屏上没有这几个字" : FirstMessage(retryRaw)));
                        return ExitFailed;
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("OCR 回执看不懂：" + ex.Message);
                    return ExitFailed;
                }
            }
            else if (!line.Has("force"))
            {
                Console.Error.WriteLine($"没点：「{windowTitle}」现在不在前台，认出的坐标属于压着它的那个窗口。");
                Console.Error.WriteLine("三选一：window --action activate 先切过去；");
                Console.Error.WriteLine("        加 --auto-activate（自动切过去重认再点）；");
                Console.Error.WriteLine("        加 --force（就要在当前位置点，风险自负）。");
                return ExitFailed;
            }
            else
            {
                Console.Out.WriteLine($"注意：「{windowTitle}」不在前台，按当前位置强行点。");
            }
        }

        Console.Out.WriteLine(approximate
            ? $"没找到一字不差的，近似认到「{found}」，点在 ({x},{y})。点错了就去看标注图，把 --text 换成屏上实际显示的那几个字。"
            : shown.Length > 0 && shown != found
                ? $"这行是「{shown}」，其中「{found}」在 ({x},{y})。"
                : $"认到「{found}」，点在 ({x},{y})。");

        string clickRaw;
        try
        {
            clickRaw = new IpcClient { ClientName = client }.SendRaw(Commands.AgentClick, new
            {
                x,
                y,
                button = line.Get("button") ?? "left",
                clicks = line.Has("double") ? 2 : 1,
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("点击失败：" + ex.Message);
            return ExitFailed;
        }

        return Report(line, Commands.AgentClick, clickRaw, identity);
    }

    /// <summary>从 OCR 回执里取第一条命中，顺带把整行原文、目标窗口名、是否在前台一起带出来。</summary>
    private static bool TryReadFirstMatch(JsonElement root, out int x, out int y, out string found, out string shown,
        out bool approximate, out string windowTitle, out bool foreground)
    {
        x = y = 0;
        found = shown = windowTitle = string.Empty;
        approximate = false;
        foreground = true;

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (data.TryGetProperty("window", out var window) && window.ValueKind == JsonValueKind.Object)
        {
            if (window.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
            {
                windowTitle = title.GetString() ?? string.Empty;
            }

            if (window.TryGetProperty("foreground", out var fg)
                && (fg.ValueKind == JsonValueKind.True || fg.ValueKind == JsonValueKind.False))
            {
                foreground = fg.ValueKind == JsonValueKind.True;
            }
        }

        if (!data.TryGetProperty("matches", out var matches)
            || matches.ValueKind != JsonValueKind.Array
            || matches.GetArrayLength() == 0)
        {
            return false;
        }

        var first = matches[0];
        if (!first.TryGetProperty("x", out var px) || !first.TryGetProperty("y", out var py))
        {
            return false;
        }

        x = px.GetInt32();
        y = py.GetInt32();
        shown = first.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
        found = first.TryGetProperty("matched", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? shown
            : shown;
        approximate = first.TryGetProperty("approximate", out var approx) && approx.ValueKind == JsonValueKind.True;
        return true;
    }

    private static bool TrySend(string client, string command, object payload, out string raw, out string error)
    {
        raw = string.Empty;
        error = string.Empty;
        try
        {
            raw = new IpcClient { ClientName = client }.SendRaw(command, payload);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static int Report(CommandLine line, string command, string raw, ClientDetector.Identity identity)
    {
        var code = ReportBody(line, command, raw);

        // 每条命令都回一行"你被认成谁"：agent 不用专门跑 whoami，
        // 第一次用就能看见自己是 Trae 还是"匿名调用方"，不对当场就能改。
        if (!line.Has("json") && command != Commands.Status)
        {
            var name = identity.Name;
            Console.Out.WriteLine(name is null
                ? "调用方  匿名（未署名；要让控制台显示真名，看 agentdesk-cli whoami 的输出）"
                : $"调用方  {name}（{identity.Source}）");
        }

        return code;
    }

    private static int ReportBody(CommandLine line, string command, string raw)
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

        if (command == Commands.Occupant)
        {
            // 谁抢着子会话：pid / 进程名 / 会话号 / 标题 / 路径。没有就明说没有。
            Console.Out.WriteLine(Text(root, "message"));
            if (root.TryGetProperty("occupants", out var occupants)
                && occupants.ValueKind == JsonValueKind.Array)
            {
                Console.Out.WriteLine("pid\tname\tsession\ttitle\tpath");
                foreach (var occupant in occupants.EnumerateArray())
                {
                    Console.Out.WriteLine(string.Join('\t',
                        Text(occupant, "pid"), Text(occupant, "name"), Text(occupant, "session"),
                        Text(occupant, "title"), Text(occupant, "path")));
                }
            }

            return ExitOk;
        }

        if (command == Commands.AgentWindows && root.TryGetProperty("data", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            // fg 列打 * 的就是前台窗口：接管前后比一下，能看出人的焦点从哪挪到了哪。
            Console.Out.WriteLine("handle\tpid\tfg\tclass\ttitle");
            foreach (var window in list.EnumerateArray())
            {
                var isForeground = window.TryGetProperty("foreground", out var fg)
                    && fg.ValueKind == JsonValueKind.True;
                Console.Out.WriteLine(string.Join('\t',
                    Text(window, "handle"), Text(window, "pid"), isForeground ? "*" : "",
                    Text(window, "class"), Text(window, "title")));
            }

            return ExitOk;
        }

        if (command == Commands.AgentCaptureAnnotated)
        {
            var annotatedMessage = Text(root, "message");
            Console.Out.WriteLine(annotatedMessage);
            if (root.TryGetProperty("data", out var annotated)
                && annotated.TryGetProperty("elements", out var elements)
                && elements.ValueKind == JsonValueKind.Array)
            {
                Console.Out.WriteLine("n\tname\ttype\tid\tx\ty\tw\th\tactions");
                foreach (var element in elements.EnumerateArray())
                {
                    Console.Out.WriteLine(string.Join('\t',
                        Text(element, "n"), Text(element, "name"), Text(element, "type"), Text(element, "id"),
                        Text(element, "x"), Text(element, "y"), Text(element, "width"), Text(element, "height"),
                        string.Join('|', element.TryGetProperty("actions", out var actions)
                            && actions.ValueKind == JsonValueKind.Array
                            ? actions.EnumerateArray().Select(a => a.GetString())
                            : Enumerable.Empty<string?>())));
                }
            }

            return ExitOk;
        }

        if (command == Commands.AgentJobList)
        {
            return PrintJobs(root);
        }

        if (command == Commands.AgentJobOutput)
        {
            return PrintJobOutput(root);
        }

        if (command == Commands.AgentDisplay)
        {
            return PrintDisplay(root);
        }

        if (command == Commands.Environment)
        {
            return PrintEnvironment(root);
        }

        if (command == Commands.AgentPs)
        {
            return PrintProcesses(root);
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

    /// <summary>
    /// env 的文本输出：把每项自检逐条列出来。
    /// 以前只打一句「完成」，人想看一眼系统版本、子会话配额还得自己加 --json。
    /// </summary>
    private static int PrintEnvironment(JsonElement root)
    {
        var items = root.TryGetProperty("items", out var value) && value.ValueKind == JsonValueKind.Array
            ? value
            : default;
        var elevated = root.TryGetProperty("elevated", out var elevatedValue) && elevatedValue.ValueKind == JsonValueKind.True;
        var hostPath = Text(root, "hostPath");

        Console.Out.WriteLine($"后台服务  {(elevated ? "管理员权限" : "普通权限")}"
                                + (string.IsNullOrWhiteSpace(hostPath) ? string.Empty : $"（{hostPath}）"));
        Console.Out.WriteLine("检查\t结果\t说明\t建议");

        var bad = 0;
        if (items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var level = Text(item, "level");
                if (level is "blocked" or "warning")
                {
                    bad++;
                }

                Console.Out.WriteLine(string.Join('\t',
                    Text(item, "title"),
                    level switch
                    {
                        "ok" => "正常",
                        "blocked" => "不满足",
                        "warning" => "要处理",
                        _ => "提醒",
                    },
                    Text(item, "summary"),
                    Text(item, "detail")));
            }
        }

        if (bad > 0)
        {
            Console.Error.WriteLine($"有 {bad} 项要处理（看上面「不满足 / 要处理」那几行）。");
            return ExitFailed;
        }

        Console.Out.WriteLine("全部通过。");
        return ExitOk;
    }

    private static int PrintProcesses(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            var reason = Text(root, "message");
            Console.Out.WriteLine(string.IsNullOrWhiteSpace(reason) ? "（没拿到进程列表）" : reason);
            return ExitOk;
        }

        var total = 0;
        foreach (var row in rows.EnumerateArray())
        {
            if (total == 0)
            {
                Console.Out.WriteLine("pid\tname\tsession\tmemMB\tstarted\tprotected\ttitle");
            }

            total++;
            Console.Out.WriteLine(string.Join('\t',
                Text(row, "pid"),
                Text(row, "name"),
                Text(row, "session"),
                Text(row, "memoryMb"),
                Text(row, "started"),
                row.TryGetProperty("protected", out var prot) && prot.ValueKind == JsonValueKind.True ? "是" : "",
                Text(row, "title")));
        }

        if (total == 0)
        {
            Console.Out.WriteLine("（子会话里没有匹配的进程）");
            return ExitOk;
        }

        Console.Out.WriteLine($"共 {total} 个进程（内存从大到小；protected 标「是」的 kill 会被拒）");
        return ExitOk;
    }

    private static int PrintJobs(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            var reason = Text(root, "message");
            Console.Out.WriteLine(string.IsNullOrWhiteSpace(reason) ? "（没拿到作业列表）" : reason);
            return ExitOk;
        }

        var total = 0;
        foreach (var row in rows.EnumerateArray())
        {
            if (total == 0)
            {
                Console.Out.WriteLine("id\t状态\tpid\t开始\t输出\t命令");
            }

            total++;
            var status = Text(row, "status") ?? string.Empty;
            var exitCode = Text(row, "exitCode");
            var statusText = status switch
            {
                "running" => "还在跑",
                "exited" => string.IsNullOrEmpty(exitCode) ? "已结束" : $"已结束({exitCode})",
                "cancelled" => "已取消",
                "timeout" => "超时",
                _ => status,
            };

            var truncated = row.TryGetProperty("truncated", out var cut) && cut.ValueKind == JsonValueKind.True;
            Console.Out.WriteLine(string.Join('\t',
                Text(row, "id"),
                statusText,
                Text(row, "pid"),
                Text(row, "startedAt"),
                (Text(row, "outputChars") ?? "0") + "字" + (truncated ? "(截断)" : string.Empty),
                (Text(row, "path") ?? string.Empty) + " " + (Text(row, "args") ?? string.Empty)));
        }

        if (total == 0)
        {
            Console.Out.WriteLine("（没有作业）");
            return ExitOk;
        }

        Console.Out.WriteLine($"共 {total} 个作业（Agent 重启过的话，之前的作业号和输出就没了）");
        return ExitOk;
    }

    private static int PrintJobOutput(JsonElement root)
    {
        var ok = root.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
        var message = Text(root, "message");

        if (!ok)
        {
            Console.Error.WriteLine(string.IsNullOrWhiteSpace(message) ? "（没拿到输出）" : message);
            return ExitFailed;
        }

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            var text = Text(data, "text") ?? string.Empty;
            if (text.Length > 0)
            {
                Console.Out.Write(text.EndsWith('\n') ? text : text + "\n");
            }
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            Console.Error.WriteLine(message);
        }

        return ExitOk;
    }

    private static int PrintDisplay(JsonElement root)
    {
        var ok = root.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
        var message = Text(root, "message");

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            var width = Text(data, "width");
            var height = Text(data, "height");
            Console.Out.WriteLine(string.IsNullOrWhiteSpace(message)
                ? $"当前 {width}×{height}"
                : message);

            var initialWidth = Text(data, "initialWidth");
            var initialHeight = Text(data, "initialHeight");
            if (!string.IsNullOrEmpty(initialWidth) && initialWidth != "0" && !string.IsNullOrEmpty(initialHeight))
            {
                Console.Out.WriteLine($"Agent 启动时 {initialWidth}×{initialHeight}（display --reset 可以改回来）");
            }

            return ok ? ExitOk : ExitFailed;
        }

        Console.Error.WriteLine(string.IsNullOrWhiteSpace(message) ? "（没拿到显示信息）" : message);
        return ok ? ExitOk : ExitFailed;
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
        var sessionId = Text(root, "childSessionId");
        Console.Out.WriteLine(sessionId is "0" or ""
            ? "分身会话  无"
            : $"分身会话  {sessionId}（Windows 会话号：这台机器上给分身单独开的那个登录会话）");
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

        // 性能信号：agent 判断"是不是卡"用这几行，不用自己去翻任务管理器。
        var workingSet = Text(root, "hostWorkingSetMb");
        var rtt = Text(root, "agentRttMs");
        var lastMs = Text(root, "lastCommandMs");
        var rttText = rtt == "-1" || rtt.Length == 0 ? "还没转发过命令（status / ensure 不算）" : rtt + " ms";
        Console.Out.WriteLine($"性能      Host 占用 {workingSet} MB，Agent 往返 {rttText}，上一条命令 {lastMs} ms");

        var watchdog = Text(root, "watchdog");
        if (!string.IsNullOrWhiteSpace(watchdog))
        {
            Console.Out.WriteLine($"看门狗    {watchdog}");
        }

        var recovery = Text(root, "agentRecovery");
        if (!string.IsNullOrWhiteSpace(recovery))
        {
            Console.Out.WriteLine($"恢复      {recovery}");
        }

        // 上一次人工接管：CLI 这边也是"不主动推"，只能人自己看这一行。
        var lastTakeover = Text(root, "lastTakeoverId");
        if (!string.IsNullOrWhiteSpace(lastTakeover))
        {
            var seconds = Text(root, "lastTakeoverSeconds");
            var auto = Bool(root, "lastTakeoverAuto") ? "自动" : "手动";
            var note = Text(root, "lastTakeoverNote");
            var held = seconds == "0" ? "没动手" : $"{seconds} 秒";
            Console.Out.WriteLine($"上次接管  {lastTakeover}（{auto}，{held}）"
                                  + (string.IsNullOrWhiteSpace(note) ? string.Empty : " " + note));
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
        "LoggingOff" => "正在注销",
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

    private static string FirstMessage(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return Text(document.RootElement, "message") is { Length: > 0 } message ? message : raw;
        }
        catch (JsonException)
        {
            return raw;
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
  status                              看会话与 Agent 状态（含 Host 占用、Agent 往返、上条命令耗时）
  whoami                              看这次调用被认成谁、凭什么
  ensure  [--timeout 40]              幂等就绪：Host 在跑、会话在、Agent 已连；没好就等到超时
                                      （Host 没起会自己借登录任务静默拉起，不需要人先去点启动）
  capture [--out 路径] [--max-width N] [--rect "x,y,w,h"] [--annotated] [--window "标题"]
                                      抓一张子会话画面（--rect 只截一块；--annotated 给可点控件编号）
  annotated [--out 路径] [--window "标题"] [--limit 24]
                                      等于 capture --annotated：图上标好编号，回执里有每个编号的桌面坐标
  ocr    [--window "标题" | --pid N] [--find "文字"] [--out 路径] [--no-annotate] [--max-width 1600]
                                      认屏幕上的字（UIA 里空的自绘界面靠它）：回每行文字和桌面坐标，
                                      另给一张画了框的标注图；--find 只要含这几个字的行；
                                      标题跟着内容变的程序（播放器、编辑器）用 --pid 认进程
  find   --text "登录" [--window "标题" | --pid N] [--click] [--auto-activate | --force]
                                      按界面上看到的字定位，--click 直接点这几个字自己的中心
                                      （菜单一行挤着好几项也不会点错），全程不猜坐标；
                                      一个字认错（免费→免彗）会退一步近似匹配，并在回执里标明；
                                      目标窗口不在前台时拒点：--auto-activate 先切过去重认，
                                      --force 硬在当前位置点
  click  --x N --y N [--button left|right|middle] [--clicks 2] [--verify [--verify-ms 1500]]
                                      --verify：点完盯画面看有没有变化，没动会明确告诉你
  uia-click --name "保存" [--automation-id "saveButton"] [--window "标题"] [--type Button]
                                      [--index 0] [--action auto|invoke|toggle|select|click]
                                      按控件点（不靠坐标），优先用控件自己的模式
  uia-set --name "用户名" --value "admin" [--window "标题"]
                                      [--range 42 | --toggle on|off | --expand | --collapse | --scroll-into-view]
                                      直接往控件里写值（不点坐标、不打字），写完回读校验；
                                      只读或不支持会明说，对手上开着别的窗口也不怕
  job run --path cmd.exe --args "/c dir" [--timeout 60]
                                      起后台作业，立刻返回作业号，不占命令通道
  job list                           列作业（状态 / pid / 已留输出量）
  job output --id 1 [--offset 0] [--tail 8000]
                                      取输出；--offset 填上次返回的位置就只取新的
  job cancel --id 1                  取消作业（连同子进程）
  display [--width 1280 --height 720] [--bits 32] [--hz 60]
                                      读/改子会话分辨率；--reset 改回 Agent 启动时的值
                                      （改缩放不算：系统缩放要注销，去「设置 → 显示」）
  rightclick --x N --y N             等于 click --button right
  doubleclick --x N --y N            等于 click --clicks 2
  drag   --from "x,y" --to "x,y" [--button left] [--steps 24]
                                      按住拖过去，中间分步走（一步到底很多程序不认）
  move   --x N --y N
  wheel  --x N --y N [--delta 120]    正数向上、负数向下
  type   --text "…" [--secret]        文本也可以从标准输入管进来；--secret 的正文不写审计日志
  key    --keys "Ctrl+S"
  clipboard [--set "…"]               不带 --set 是读，带了是写
  push   --from "本地路径" [--to "目标路径"]
                                      把文件放进子会话（默认 %TEMP%），输出目标全路径
  pull   --from "子会话路径" [--to "本机路径"]
                                      把子会话里的文件取回本机（默认 下载 目录）
  windows                             列出子会话的顶层窗口
  window --title "记事本" --action activate|maximize|minimize|restore|close|move
                                      管窗口；move 配 --x --y --width --height
                                      标题带 * （没保存）时 close 要加 --force 才真关
  uia    [--window "标题"] [--depth 5] [--max 200]
                                      导出控件树（名字、矩形、能不能点），比截图省得多
  wait   --uia "保存" [--gone] [--automation-id id] [--window "标题"] [--timeout 20]
          --window "标题" | --gone "标题" | --state Running | --stable
                                      等条件成立，而不是盲等 sleep（--interval 400）
  diff   [--since 基准.png] [--out 当前.png] [--threshold 8]
                                      抓图；给了基准就比出变化比例和变化区域
  keep-awake [--for 600] | --off      让子会话别休眠/熄屏/锁屏；--for 到点自动恢复
  watchdog [--idle 180] | --off       静默但画面在动时，自动把控制权交回人
  record --out task.json              从标准输入读一行条命令，执行并录成任务文件
  replay --in task.json               把录好的任务重跑一遍（遇错停，--continue-on-error 跑完）
  shell  --path notepad.exe [--args "…"] [--wait 3000]
                                      不带 --wait 只报 pid；带 --wait 等它退出，回退出码和输出
  ps     [--name "chrome"]            列子会话里的进程（pid、名字、窗口标题、内存）
  kill   --pid 1234 | --name chrome [--all] [--tree] [--force]
                                      结束子会话里的进程；系统关键进程与 Agent 自身会被拒
  start                               让后台服务建一个新会话
  logoff                              注销当前会话
  shutdown                            让后台服务退出（会先注销）
  watch  [--off]                      开/关观看模式（只读，键鼠进不去）
  occupant [--kick PID]               谁占着子会话（加载 RDP 控件的第三方进程）；--kick 结束它
  takeover [--for 120] [--reason "…"] 把控制权交给人工 N 秒，到点自动交回
  takeover --release                  立刻交回给 agent（回执带你动了多久、改了什么）
  takeover report [--id xxx]          看过去几次人工接管：时长、窗口增删、控件改动
  lease  [--ttl 120] [--reason "…"]   租下这个座位（多个 agent 抢同一个子会话时用）
  lease  --renew                      续期（干到一半别让它过期）
  lease  --release                    释放，别再占着
  lease  --status                     谁在占、还剩几秒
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

    /// <summary>第二个位置参数：给 <c>job run</c> / <c>job output</c> 这种"命令 子命令"用。</summary>
    public string? SubCommand { get; private set; }

    public static CommandLine Parse(string[] args)
    {
        var line = new CommandLine();
        for (var index = 0; index < args.Length; index++)
        {
            var token = args[index];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                if (line.Command is null)
                {
                    line.Command = token;
                }
                else if (line.SubCommand is null)
                {
                    line.SubCommand = token;
                }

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
