using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Cli;

internal static partial class Program
{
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
}
