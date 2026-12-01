using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Mcp;

/// <summary>MCP 工具清单与执行。所有动作最后都落到 Host 的 IPC 上，和命令行、HTTP 走同一套。</summary>
internal static class Tools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static object[] Definitions =>
    [
        Def("agentdesk_status", "看当前状态：会话在不在、Agent 连没连、谁在操作、控制权归谁、有没有排队。动手前先看一眼。"),
        Def("agentdesk_screenshot", "抓子会话的当前画面，返回图片路径和实际尺寸。默认缩到 1280 宽，图上量到的坐标要按回执里的缩放换算成桌面像素。要原尺寸传 maxWidth:0。",
            Prop("maxWidth", "integer", "缩放后的宽度，默认 1280；0 表示不缩放"),
            Prop("path", "string", "另存到这个路径；不传就存到临时目录")),
        Def("agentdesk_windows", "列出子会话的顶层窗口（句柄、进程 id、类名、标题）。想找窗口又不知道准确标题时用它。"),
        Def("agentdesk_uia", "导出控件树：每个控件的类型、名字、矩形、可用动作。比看图猜坐标稳，优先用它定位按钮和输入框。",
            Prop("window", "string", "只看这个窗口（标题包含即可）；不给就整个桌面"),
            Prop("depth", "integer", "最多往下几层，默认 5"),
            Prop("max", "integer", "最多多少个控件，默认 200")),
        Def("agentdesk_click", "在指定坐标点击。坐标是子会话桌面像素。clicks=2 双击，button=right 右键。",
            Prop("x", "integer", "桌面像素 x"), Prop("y", "integer", "桌面像素 y"),
            Prop("button", "string", "left / right / middle，默认 left"),
            Prop("clicks", "integer", "点几次，默认 1；2 就是双击")),
        Def("agentdesk_drag", "按住从一点拖到另一点（中间分步移动，拖选文字、拖文件都靠这个）。",
            Prop("fromX", "integer", "起点 x"), Prop("fromY", "integer", "起点 y"),
            Prop("toX", "integer", "终点 x"), Prop("toY", "integer", "终点 y"),
            Prop("steps", "integer", "分几步移动，默认 24；太小有些程序认不出拖拽")),
        Def("agentdesk_move", "把指针移到指定位置，不点击。",
            Prop("x", "integer", "桌面像素 x"), Prop("y", "integer", "桌面像素 y")),
        Def("agentdesk_scroll", "在指定位置滚动滚轮。delta 正数向上，一格通常是 120。",
            Prop("x", "integer", "桌面像素 x"), Prop("y", "integer", "桌面像素 y"),
            Prop("delta", "integer", "滚动量，默认 120")),
        Def("agentdesk_type", "输入一段文字（走键盘事件，不是粘贴，中文也能打）。", Prop("text", "string", "要输入的文字")),
        Def("agentdesk_key", "按组合键，例如 Ctrl+S、Alt+F4、Enter、Win+R。", Prop("keys", "string", "组合键写法：Ctrl+Shift+S")),
        Def("agentdesk_clipboard_read", "读子会话的剪贴板。"),
        Def("agentdesk_clipboard_write", "写子会话的剪贴板，之后可以用 Ctrl+V 粘。", Prop("text", "string", "要写进去的文字")),
        Def("agentdesk_push_file", "把本机的文件放进子会话能访问的位置（同一个文件系统，等于复制）。",
            Prop("from", "string", "本机文件路径"), Prop("to", "string", "目标路径，可以是目录"),
            Prop("allowDangerous", "boolean", "目标在系统目录时要显式传 true")),
        Def("agentdesk_launch", "在子会话里启动一个程序。waitMs>0 会等它退出并返回退出码与输出。",
            Prop("path", "string", "可执行文件路径或名字，例如 notepad.exe"),
            Prop("arguments", "string", "命令行参数"),
            Prop("waitMs", "integer", "等多久（毫秒）；0 表示只启动不等"),
            Prop("allowDangerous", "boolean", "要跑 .ps1/.bat/.cmd 等脚本时必须显式传 true")),
        Def("agentdesk_wait", "等条件成立再继续：窗口出现、窗口消失、会话状态、或画面不再变化。比 sleep 准。",
            Prop("window", "string", "等这个窗口出现（标题包含即可）"),
            Prop("gone", "string", "等这个窗口消失"),
            Prop("state", "string", "等会话状态变成这个值，例如 Running"),
            Prop("stable", "boolean", "等画面连续两次抓图完全一致"),
            Prop("timeoutSec", "integer", "最多等几秒，默认 30"),
            Prop("intervalMs", "integer", "多久查一次，默认 400")),
        Def("agentdesk_diff", "抓一张图并和基准图逐像素比，返回变化比例和变化区域 —— 用来确认自己的操作到底生效了没有。不给 since 就先存一张当基准。",
            Prop("since", "string", "基准图路径"),
            Prop("out", "string", "当前图另存路径"),
            Prop("threshold", "integer", "单像素三通道差超过多少才算变化，默认 8"),
            Prop("maxWidth", "integer", "缩放宽度，默认原尺寸")),
        Def("agentdesk_takeover", "把控制权交给人工 N 秒（到点自动交回），或立刻交回给 agent。人正在操作时你的点击会被拒，回执里有剩余秒数。",
            Prop("seconds", "integer", "接管多少秒，默认 120"),
            Prop("reason", "string", "告诉对方为什么接管"),
            Prop("release", "boolean", "true 表示立刻交回")),
        Def("agentdesk_audit", "看最近谁做了什么：调用方、命令、成功与否、耗时。排查“刚才那步到底谁干的”时用。",
            Prop("tail", "integer", "最近多少条，默认 20")),
        Def("agentdesk_watch", "开关观看模式。开着的时候所有输入命令都会被拒（只看不动）。", Prop("enabled", "boolean", "true 开，false 关")),
    ];

    public static (string Text, bool Failed) Run(string name, JsonElement arguments, string caller) => name switch
    {
        "agentdesk_status" => Status(caller),
        "agentdesk_screenshot" => Send(caller, Commands.AgentCapture, new
        {
            maxWidth = Int(arguments, "maxWidth") ?? 1280,
            path = Str(arguments, "path"),
        }),
        "agentdesk_windows" => Send(caller, Commands.AgentWindows, null),
        "agentdesk_uia" => Send(caller, Commands.AgentUia, new
        {
            window = Str(arguments, "window"),
            depth = Int(arguments, "depth") ?? 5,
            max = Int(arguments, "max") ?? 200,
        }),
        "agentdesk_click" => Send(caller, Commands.AgentClick, new
        {
            x = Int(arguments, "x") ?? 0,
            y = Int(arguments, "y") ?? 0,
            button = Str(arguments, "button") ?? "left",
            clicks = Int(arguments, "clicks") ?? 1,
        }),
        "agentdesk_drag" => Send(caller, Commands.AgentDrag, new
        {
            fromX = Int(arguments, "fromX") ?? 0,
            fromY = Int(arguments, "fromY") ?? 0,
            toX = Int(arguments, "toX") ?? 0,
            toY = Int(arguments, "toY") ?? 0,
            steps = Int(arguments, "steps") ?? 24,
        }),
        "agentdesk_move" => Send(caller, Commands.AgentMove, new
        {
            x = Int(arguments, "x") ?? 0,
            y = Int(arguments, "y") ?? 0,
        }),
        "agentdesk_scroll" => Send(caller, Commands.AgentWheel, new
        {
            x = Int(arguments, "x") ?? 0,
            y = Int(arguments, "y") ?? 0,
            delta = Int(arguments, "delta") ?? 120,
        }),
        "agentdesk_type" => Send(caller, Commands.AgentType, new { text = Str(arguments, "text") ?? string.Empty }),
        "agentdesk_key" => Send(caller, Commands.AgentKey, new { keys = Str(arguments, "keys") ?? string.Empty }),
        "agentdesk_clipboard_read" => Send(caller, Commands.AgentClipboardGet, null),
        "agentdesk_clipboard_write" => Send(caller, Commands.AgentClipboardSet, new { text = Str(arguments, "text") ?? string.Empty }),
        "agentdesk_push_file" => Send(caller, Commands.PushFile, new
        {
            from = Str(arguments, "from"),
            to = Str(arguments, "to"),
            allowDangerous = Bool(arguments, "allowDangerous"),
        }),
        "agentdesk_launch" => Send(caller, Commands.AgentShell, new
        {
            path = Str(arguments, "path"),
            arguments = Str(arguments, "arguments") ?? string.Empty,
            wait = Int(arguments, "waitMs") ?? 0,
            allowDangerous = Bool(arguments, "allowDangerous"),
        }),
        "agentdesk_wait" => Wait(arguments, caller),
        "agentdesk_diff" => Diff(arguments, caller),
        "agentdesk_takeover" => Send(caller, Commands.Takeover, Bool(arguments, "release")
            ? new { released = true }
            : new { released = false, seconds = Int(arguments, "seconds") ?? 120, reason = Str(arguments, "reason") }),
        "agentdesk_audit" => Audit(arguments, caller),
        _ => ($"没有 {name} 这个工具。可用：agentdesk_status / agentdesk_screenshot / agentdesk_windows / "
              + "agentdesk_uia / agentdesk_click / agentdesk_drag / agentdesk_move / agentdesk_scroll / "
              + "agentdesk_type / agentdesk_key / agentdesk_clipboard_read / agentdesk_clipboard_write / "
              + "agentdesk_push_file / agentdesk_launch / agentdesk_wait / agentdesk_diff / "
              + "agentdesk_takeover / agentdesk_audit / agentdesk_watch", true),
    };

    private static (string Text, bool Failed) Wait(JsonElement arguments, string caller)
    {
        var window = Str(arguments, "window");
        var gone = Str(arguments, "gone");
        var state = Str(arguments, "state");
        var stable = Bool(arguments, "stable");
        if (window is null && gone is null && state is null && !stable)
        {
            return ("wait 至少给一个条件：window / gone / state / stable。", true);
        }

        var timeout = Math.Max(1, Int(arguments, "timeoutSec") ?? 30);
        var interval = Math.Max(100, Int(arguments, "intervalMs") ?? 400);
        var deadline = DateTime.UtcNow.AddSeconds(timeout);
        var started = DateTime.UtcNow;
        var previousHash = string.Empty;
        var stableHits = 0;
        var shot = Path.Combine(Path.GetTempPath(), $"agentdesk-mcp-wait-{Environment.ProcessId}.png");

        while (DateTime.UtcNow < deadline)
        {
            if (window is not null && WindowPresent(caller, window))
            {
                return ($"窗口出现了：{window}（{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms）", false);
            }

            if (gone is not null && !WindowPresent(caller, gone))
            {
                return ($"窗口消失了：{gone}（{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms）", false);
            }

            if (state is not null)
            {
                var (text, _) = Send(caller, Commands.Status, null);
                using var document = JsonDocument.Parse(text.Length > 0 && text[0] == '{' ? text : "{}");
                _ = document;
                if (StatusIs(caller, state))
                {
                    return ($"状态到了：{state}（{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms）", false);
                }
            }

            if (stable)
            {
                Send(caller, Commands.AgentCapture, new { path = shot, maxWidth = 640 });
                if (File.Exists(shot))
                {
                    var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(shot)));
                    if (hash == previousHash)
                    {
                        stableHits++;
                        if (stableHits >= 2)
                        {
                            return ($"画面稳定了（{(DateTime.UtcNow - started).TotalMilliseconds:F0} ms）", false);
                        }
                    }
                    else
                    {
                        stableHits = 0;
                        previousHash = hash;
                    }
                }
            }

            Thread.Sleep(interval);
        }

        return ($"等了 {timeout} 秒还没等到：{window ?? gone ?? state ?? "画面稳定"}。"
                 + "确认一下目标是不是真的会出现（agentdesk_windows 看现在有哪些窗口）。", true);
    }

    private static bool StatusIs(string caller, string wanted)
    {
        if (!IpcClient.IsHostRunning())
        {
            return false;
        }

        var raw = new IpcClient { ClientName = caller }.SendRaw(Commands.Status);
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.TryGetProperty("state", out var state)
               && string.Equals(state.GetString(), wanted, StringComparison.OrdinalIgnoreCase);
    }

    private static bool WindowPresent(string caller, string titleFragment)
    {
        if (!IpcClient.IsHostRunning())
        {
            return false;
        }

        var raw = new IpcClient { ClientName = caller }.SendRaw(Commands.AgentWindows);
        using var document = JsonDocument.Parse(raw);
        if (!document.RootElement.TryGetProperty("data", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in list.EnumerateArray())
        {
            var title = Str(item, "title");
            if (!string.IsNullOrEmpty(title) && title.Contains(titleFragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static (string Text, bool Failed) Diff(JsonElement arguments, string caller)
    {
        var since = Str(arguments, "since");
        var threshold = Math.Max(0, Int(arguments, "threshold") ?? 8);
        var current = Str(arguments, "out")
                      ?? Path.Combine(Path.GetTempPath(), $"agentdesk-mcp-diff-{DateTime.Now:HHmmss}.png");
        var maxWidth = Int(arguments, "maxWidth") ?? 0;

        var (captureText, captureFailed) = Send(caller, Commands.AgentCapture, new { path = current, maxWidth });
        if (captureFailed)
        {
            return ("抓图失败：" + captureText, true);
        }

        if (since is null)
        {
            return ($"基准图存好了：{current}\n下次带 since 参数传这个路径就能比。", false);
        }

        if (!File.Exists(since))
        {
            return ($"找不到基准图：{since}", true);
        }

        try
        {
            using var before = new Bitmap(since);
            using var after = new Bitmap(current);
            if (before.Width != after.Width || before.Height != after.Height)
            {
                return ($"尺寸变了：{before.Width}x{before.Height} → {after.Width}x{after.Height}\n当前图：{current}", false);
            }

            var result = Measure(before, after, threshold);
            if (result.Changed == 0)
            {
                return ("两张图一样（没有任何像素变化）—— 如果预期有变化，说明刚才那步没生效。\n当前图：" + current, false);
            }

            return ($"变化 {result.Ratio:P2}（{result.Changed:N0} 像素，阈值 {threshold}），"
                    + $"区域 x={result.Left} y={result.Top} {result.Width}x{result.Height}\n当前图：{current}", false);
        }
        catch (Exception ex)
        {
            return ("比图失败：" + ex.Message, true);
        }
    }

    private static (string Text, bool Failed) Audit(JsonElement arguments, string caller)
    {
        var (text, failed) = Send(caller, Commands.Audit, new { tail = Int(arguments, "tail") ?? 20 });
        if (failed)
        {
            return (text, true);
        }

        // Host 返回的是每行一段 JSON，翻译成一行一条好读的。
        var lines = new List<string>();
        var start = text.IndexOf('[');
        var end = text.LastIndexOf(']');
        if (start >= 0 && end > start)
        {
            try
            {
                using var document = JsonDocument.Parse(text[start..(end + 1)]);
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    var raw = item.GetString();
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    try
                    {
                        using var entry = JsonDocument.Parse(raw);
                        var root = entry.RootElement;
                        var at = Str(root, "at") ?? string.Empty;
                        var callerName = Str(root, "caller") ?? "匿名";
                        var command = Str(root, "command") ?? string.Empty;
                        var ok = Bool(root, "ok");
                        var message = Str(root, "message") ?? string.Empty;
                        var elapsedMs = Int(root, "elapsedMs") ?? 0;
                        var time = DateTimeOffset.TryParse(at, out var parsed) ? parsed.ToLocalTime().ToString("HH:mm:ss") : at;
                        lines.Add($"{time} {(ok ? "✓" : "✗")} {callerName} {CommandText.Describe(command)} {elapsedMs}ms "
                                  + (message.Length > 120 ? message[..120] + "…" : message));
                    }
                    catch (JsonException)
                    {
                        lines.Add(raw);
                    }
                }
            }
            catch (JsonException)
            {
                // 解析不了就把原文给出去。
            }
        }

        if (lines.Count == 0)
        {
            return (text, false);
        }

        return (string.Join("\n", lines), false);
    }

    private readonly record struct ChangeInfo(int Changed, double Ratio, int Left, int Top, int Width, int Height);

    private static ChangeInfo Measure(Bitmap before, Bitmap after, int threshold)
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

    private static (string Text, bool Failed) Send(string caller, string command, object? arguments)
    {
        if (!IpcClient.IsHostRunning())
        {
            return ("后台服务没在运行。让用户在 AgentDesk 控制台点「启动并连接」。", true);
        }

        string raw;
        try
        {
            raw = new IpcClient { ClientName = caller }.SendRaw(command, arguments);
        }
        catch (Exception ex)
        {
            return ("连不上后台服务：" + ex.Message + "。让用户在控制台点「启动并连接」。", true);
        }

        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        var ok = !(root.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.False);
        var message = root.TryGetProperty("message", out var messageValue) && messageValue.ValueKind == JsonValueKind.String
            ? messageValue.GetString()
            : null;

        var text = new StringBuilder(message ?? (ok ? "完成" : "失败"));
        if (root.TryGetProperty("data", out var data)
            && data.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            text.Append('\n').Append(JsonSerializer.Serialize(data, Json));
        }

        return (text.ToString(), !ok);
    }

    /// <summary>status 的响应是结构化字段、没有 message，这里翻成人话。</summary>
    private static (string Text, bool Failed) Status(string caller)
    {
        if (!IpcClient.IsHostRunning())
        {
            return ("后台服务没在运行。让用户在 AgentDesk 控制台点「启动并连接」。", true);
        }

        var raw = new IpcClient { ClientName = caller }.SendRaw(Commands.Status);
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;

        var state = Str(root, "state") ?? "?";
        var sessionId = Int(root, "childSessionId") ?? 0;
        var text = new StringBuilder();
        text.Append(state switch
        {
            "Running" => $"会话在跑（子会话 {sessionId}），可以开始操作。",
            "Ready" or "Launching" => $"会话正在准备（{state}），稍等一下再动手。",
            _ => $"会话状态是 {state}，现在动不了。让用户在控制台点「启动并连接」。",
        });

        if (Bool(root, "watchMode"))
        {
            text.Append("\n观看模式开着：所有输入命令都会被拒。要动手先 agentdesk_watch {enabled:false}。");
        }

        var owner = Str(root, "owner");
        if (owner == "human")
        {
            var until = Int(root, "ownerUntilUnixMs") ?? 0;
            var left = until > 0
                ? Math.Max(0, (until - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000)
                : 0;
            var reason = Str(root, "ownerReason");
            text.Append($"\n人工正在操作，还剩 {left} 秒自动交回")
                .Append(string.IsNullOrWhiteSpace(reason) ? "。" : $"（{reason}）。")
                .Append("这期间的输入会被拒；确认人已经走开就用 agentdesk_takeover {release:true} 拿回来。");
        }

        var queued = Int(root, "queuedCommands") ?? 0;
        if (queued > 0)
        {
            text.Append($"\n有 {queued} 个操作在排队，说明有别人也在动手，别抢。");
        }

        var lastAction = Str(root, "lastAction");
        if (!string.IsNullOrWhiteSpace(lastAction))
        {
            text.Append($"\n最近动作：{CommandText.Describe(lastAction)}（{Str(root, "clientName") ?? "未知调用方"}）");
        }

        var error = Str(root, "lastError");
        if (!string.IsNullOrWhiteSpace(error))
        {
            text.Append("\n错误：" + error);
        }

        var downs = state is not "Running";
        return (text.ToString(), downs);
    }

    private static Dictionary<string, object> Def(string name, string description,
        params KeyValuePair<string, object>[] properties)
    {
        var props = new Dictionary<string, object>();
        foreach (var pair in properties)
        {
            props[pair.Key] = pair.Value;
        }

        return new Dictionary<string, object>
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = props,
                ["additionalProperties"] = false,
            },
        };
    }

    /// <summary>一个参数定义。调用方按 { 名字: 说明 } 传，这里转成 JSON Schema 的一段。</summary>
    private static KeyValuePair<string, object> Prop(string name, string type, string description) =>
        new(name, new Dictionary<string, object> { ["type"] = type, ["description"] = description });

    private static string? Str(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Int(JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out var number) ? number : (int)value.GetDouble(),
            JsonValueKind.String => int.TryParse(value.GetString(), out var parsed) ? parsed : null,
            _ => null,
        };
    }

    private static bool Bool(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.True;
}
