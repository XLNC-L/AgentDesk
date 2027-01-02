using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Mcp;

/// <summary>MCP 工具清单与执行。所有动作最后都落到 Host 的 IPC 上，和命令行、HTTP 走同一套。</summary>
internal static partial class Tools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>调用方在参数里自报的名字（<c>who</c>）。没传返回 null。</summary>
    public static string? DeclaredWho(JsonElement arguments) => Str(arguments, "who")?.Trim();

    /// <summary>
    /// 这条工具是不是"要动手"的。只读的不拦——先看一眼状态还要先报名，太折腾；
    /// 点击、输入、起程序、删进程这些才要求署名，免得事后审计里只剩"未知调用方"。
    /// </summary>
    public static bool NeedsSignature(string tool) => !ReadOnlyTools.Contains(tool);

    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.Ordinal)
    {
        "agentdesk_status", "agentdesk_screenshot", "agentdesk_windows", "agentdesk_uia",
        "agentdesk_ocr", "agentdesk_annotated", "agentdesk_capture_rect", "agentdesk_diff",
        "agentdesk_wait", "agentdesk_audit", "agentdesk_who", "agentdesk_ps",
        "agentdesk_clipboard_read", "agentdesk_job_list", "agentdesk_job_output",
    };

    public static (string Text, bool Failed) Run(string name, JsonElement arguments, string caller) => name switch
    {
        "agentdesk_status" => Status(caller),
        "agentdesk_logoff" => Send(caller, Commands.Logoff, new { allowDangerous = Bool(arguments, "allowDangerous") }),
        "agentdesk_screenshot" => Send(caller, Commands.AgentCapture, new
        {
            maxWidth = Int(arguments, "maxWidth") ?? 1280,
            path = Str(arguments, "path"),
        }),
        "agentdesk_windows" => Send(caller, Commands.AgentWindows, null),
        "agentdesk_ocr" => Send(caller, Commands.AgentOcr, new
        {
            window = Str(arguments, "window"),
            pid = Int(arguments, "pid") ?? 0,
            find = Str(arguments, "find"),
            maxWidth = Int(arguments, "maxWidth") ?? 1600,
            annotate = !(arguments.TryGetProperty("annotate", out var ocrAnnotate)
                         && ocrAnnotate.ValueKind == JsonValueKind.False),
        }),
        "agentdesk_find_click" => FindClick(caller, arguments),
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
        "agentdesk_ps" => Send(caller, Commands.AgentPs, new { name = Str(arguments, "name") }),
        "agentdesk_kill" => Send(caller, Commands.AgentKill, new
        {
            pid = Int(arguments, "pid") ?? 0,
            name = Str(arguments, "name"),
            all = Bool(arguments, "all"),
            force = Bool(arguments, "force"),
            tree = Bool(arguments, "tree"),
        }),
        "agentdesk_wait" => Wait(arguments, caller),
        "agentdesk_diff" => Diff(arguments, caller),
        "agentdesk_takeover" => Send(caller, Commands.Takeover, Str(arguments, "action") is { } takeoverAction
            ? new { action = takeoverAction, id = Str(arguments, "id"), limit = Int(arguments, "limit") ?? 20 }
            : Bool(arguments, "release")
                ? new { released = true }
                : new
                {
                    released = false,
                    seconds = Int(arguments, "seconds") ?? 120,
                    reason = Str(arguments, "reason"),
                    auto = Bool(arguments, "auto"),
                }),
        "agentdesk_lease" => Lease(arguments, caller),
        "agentdesk_audit" => Audit(arguments, caller),
        "agentdesk_uia_click" => Send(caller, Commands.AgentUiaClick, new
        {
            name = Str(arguments, "name"),
            automationId = Str(arguments, "automationId"),
            window = Str(arguments, "window"),
            type = Str(arguments, "type"),
            index = Int(arguments, "index") ?? 0,
            action = Str(arguments, "action") ?? "auto",
        }),
        "agentdesk_uia_set" => Send(caller, Commands.AgentUiaSet, new
        {
            name = Str(arguments, "name"),
            automationId = Str(arguments, "automationId"),
            window = Str(arguments, "window"),
            type = Str(arguments, "type"),
            index = Int(arguments, "index") ?? 0,
            value = Str(arguments, "value"),
            range = Str(arguments, "range"),
            toggle = Str(arguments, "toggle"),
            expand = Str(arguments, "expand"),
            scrollIntoView = Bool(arguments, "scrollIntoView"),
        }),
        "agentdesk_job_run" => Send(caller, Commands.AgentJobRun, new
        {
            path = Str(arguments, "path"),
            args = Str(arguments, "args"),
            timeout = Int(arguments, "timeout") ?? 0,
        }),
        "agentdesk_job_list" => Send(caller, Commands.AgentJobList, new { }),
        "agentdesk_job_output" => Send(caller, Commands.AgentJobOutput, new
        {
            id = Int(arguments, "id") ?? 0,
            offset = Int(arguments, "offset") ?? 0,
            tail = Int(arguments, "tail") ?? 0,
        }),
        "agentdesk_job_cancel" => Send(caller, Commands.AgentJobCancel, new
        {
            id = Int(arguments, "id") ?? 0,
        }),
        "agentdesk_display" => Send(caller, Commands.AgentDisplay, new
        {
            width = Int(arguments, "width") ?? 0,
            height = Int(arguments, "height") ?? 0,
            bits = Int(arguments, "bits") ?? 0,
            hz = Int(arguments, "hz") ?? 0,
            reset = Bool(arguments, "reset"),
        }),
        "agentdesk_wait_uia" => WaitUia(arguments, caller, Str(arguments, "name")),
        "agentdesk_pull_file" => Send(caller, Commands.PullFile, new
        {
            from = Str(arguments, "from"),
            to = Str(arguments, "to"),
            allowDangerous = Bool(arguments, "allowDangerous"),
        }),
        "agentdesk_window" => Send(caller, Commands.AgentWindow, new
        {
            title = Str(arguments, "title"),
            handle = Int(arguments, "handle") ?? 0,
            action = Str(arguments, "action") ?? "activate",
            x = Int(arguments, "x") ?? 0,
            y = Int(arguments, "y") ?? 0,
            width = Int(arguments, "width") ?? 0,
            height = Int(arguments, "height") ?? 0,
            force = Bool(arguments, "force"),
        }),
        "agentdesk_keep_awake" => Send(caller, Commands.AgentKeepAwake, new
        {
            enabled = !(arguments.TryGetProperty("enabled", out var awake) && awake.ValueKind == JsonValueKind.False),
            seconds = Int(arguments, "seconds") ?? 0,
        }),
        "agentdesk_watchdog" => Send(caller, Commands.Watchdog, new
        {
            enabled = Bool(arguments, "enabled"),
            idleSeconds = Int(arguments, "idleSeconds") ?? 180,
        }),
        "agentdesk_annotated" => Send(caller, Commands.AgentCaptureAnnotated, new
        {
            window = Str(arguments, "window"),
            limit = Int(arguments, "limit") ?? 24,
            maxWidth = Int(arguments, "maxWidth") ?? 1280,
        }),
        "agentdesk_capture_rect" => Send(caller, Commands.AgentCapture, new
        {
            path = Str(arguments, "path"),
            maxWidth = 0,
            rect = new
            {
                x = Int(arguments, "x") ?? 0,
                y = Int(arguments, "y") ?? 0,
                w = Int(arguments, "width") ?? 0,
                h = Int(arguments, "height") ?? 0,
            },
        }),
        _ => ($"没有 {name} 这个工具。可用：agentdesk_status / agentdesk_screenshot / agentdesk_windows / "
              + "agentdesk_uia / agentdesk_click / agentdesk_drag / agentdesk_move / agentdesk_scroll / "
              + "agentdesk_type / agentdesk_key / agentdesk_clipboard_read / agentdesk_clipboard_write / "
              + "agentdesk_push_file / agentdesk_launch / agentdesk_wait / agentdesk_diff / "
              + "agentdesk_takeover / agentdesk_audit / agentdesk_watch / agentdesk_uia_click / "
              + "agentdesk_wait_uia / agentdesk_pull_file / agentdesk_window / agentdesk_keep_awake / "
              + "agentdesk_watchdog / agentdesk_ps / agentdesk_kill / agentdesk_uia_set"
              + " / agentdesk_job_run / agentdesk_job_list / agentdesk_job_output / agentdesk_job_cancel"
              + " / agentdesk_display", true),
    };

    /// <summary>
    /// 租约：只有 acquire 默认 120 秒；renew 不写 ttl 就不传，让 Host 沿用上一次的值。
    /// </summary>
    private static (string Text, bool IsError) Lease(JsonElement arguments, string caller)
    {
        var action = Str(arguments, "action") ?? "acquire";
        var payload = new Dictionary<string, object?>
        {
            ["action"] = action,
            ["reason"] = Str(arguments, "reason"),
        };

        var ttl = Int(arguments, "ttl");
        if (ttl is not null)
        {
            payload["ttl"] = ttl.Value;
        }
        else if (action == "acquire")
        {
            payload["ttl"] = 120;
        }

        return Send(caller, Commands.Lease, payload);
    }

    /// <summary>从 capture 回执里取 64×36 灰度指纹（base64）。没有就返回 null。</summary>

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

    /// <summary>
    /// 按界面上看到的字点：先 OCR 拿坐标，再发一次 click。
    /// 自绘界面（UIA 里空的那种）就靠这条，不用模型自己看图估坐标。
    /// </summary>
    private static (string Text, bool Failed) FindClick(string caller, JsonElement arguments)
    {
        var find = Str(arguments, "text");
        if (string.IsNullOrWhiteSpace(find))
        {
            return ("find_click 需要 text：界面上要点的文字。", true);
        }

        if (!HostWake.Ensure())
        {
            return ("未能通过控制台或登录任务唤起后台服务，请检查后台常驻设置。", true);
        }

        var ipc = new IpcClient { ClientName = caller };
        var windowName = Str(arguments, "window") ?? string.Empty;
        var autoActivate = arguments.TryGetProperty("autoActivate", out var autoValue)
                           && autoValue.ValueKind == JsonValueKind.True;

        // 认字和解析抽成局部函数：目标不在前台时要「切前台 → 重认 → 再点」，同一段流程得跑两遍。
        (int X, int Y, int Hits, string Found, bool Approximate, string Window, bool Foreground, string? Error) Recognize()
        {
            string ocrRaw;
            try
            {
                ocrRaw = ipc.SendRaw(Commands.AgentOcr, new
                {
                    find,
                    window = windowName,
                    pid = Int(arguments, "pid") ?? 0,
                    maxWidth = Int(arguments, "maxWidth") ?? 1600,
                    annotate = false,
                });
            }
            catch (Exception ex)
            {
                return (0, 0, 0, string.Empty, false, windowName, true, "连不上后台服务：" + ex.Message);
            }

            using var document = JsonDocument.Parse(ocrRaw);
            var root = document.RootElement;

            if (root.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.False)
            {
                var why = root.TryGetProperty("message", out var m) ? m.GetString() : null;
                return (0, 0, 0, string.Empty, false, windowName, true, why ?? "没认出要点的文字。");
            }

            if (!OcrResult.TryReadFirstMatch(root, out var x, out var y, out var found, out _,
                    out var approximate, out var title, out var foreground, out var hits))
                return (0, 0, 0, string.Empty, false, windowName, true, "这屏上没认出要点的文字。");

            return (x, y, hits, found, approximate,
                string.IsNullOrWhiteSpace(title) ? windowName : title, foreground, null);
        }

        var hit = Recognize();
        if (hit.Error is not null)
        {
            return (hit.Error, true);
        }

        if (!hit.Foreground)
        {
            if (autoActivate && !string.IsNullOrWhiteSpace(hit.Window))
            {
                try
                {
                    ipc.SendRaw(Commands.AgentWindow, new
                    {
                        title = hit.Window,
                        handle = 0L,
                        action = "activate",
                        x = 0,
                        y = 0,
                        width = 0,
                        height = 0,
                    });
                }
                catch (Exception ex)
                {
                    return ($"「{hit.Window}」不在前台，切前台失败：{ex.Message}", true);
                }

                // 切窗口有动画，等它落定再认，否则还是抓到旧画面。
                Thread.Sleep(350);
                hit = Recognize();
                if (hit.Error is not null)
                {
                    return ("切到前台后还是没认到：" + hit.Error, true);
                }

                if (!hit.Foreground)
                {
                    return ($"切了但「{hit.Window}」还是没到前台，不敢点（可能被别的窗口抢了焦点）。", true);
                }
            }
            else
            {
                return ($"没点：「{hit.Window}」现在不在前台，认出的坐标属于压着它的那个窗口。"
                        + "先 window 的 activate 切过去，或者调用时带 autoActivate=true。", true);
            }
        }

        string clickRaw;
        try
        {
            clickRaw = ipc.SendRaw(Commands.AgentClick, new
            {
                x = hit.X,
                y = hit.Y,
                button = Str(arguments, "button") ?? "left",
                clicks = Int(arguments, "clicks") ?? 1,
            });
        }
        catch (Exception ex)
        {
            return ($"认到「{hit.Found}」@({hit.X},{hit.Y})，但点击失败：{ex.Message}", true);
        }

        using var clickDocument = JsonDocument.Parse(clickRaw);
        var clickRoot = clickDocument.RootElement;
        var clickOk = !(clickRoot.TryGetProperty("ok", out var clickOkValue) && clickOkValue.ValueKind == JsonValueKind.False);
        var clickMessage = clickRoot.TryGetProperty("message", out var clickMessageValue)
            ? clickMessageValue.GetString()
            : null;

        var text = hit.Approximate
            ? $"没找到一字不差的，近似认到「{hit.Found}」（命中 {hit.Hits} 处），点了 ({hit.X},{hit.Y})。点错了就换成屏上实际显示的那几个字。"
            : $"认到「{hit.Found}」（命中 {hit.Hits} 处），点了 ({hit.X},{hit.Y})。";
        if (!string.IsNullOrWhiteSpace(clickMessage))
        {
            text += "\n" + clickMessage;
        }

        if (hit.Hits > 1)
        {
            text += "\n还有别的同名文字：点错了就把 window 写具体些，或先用 agentdesk_ocr 看完整清单。";
        }

        return (text, !clickOk);
    }

    private static (string Text, bool Failed) Send(string caller, string command, object? arguments,
        DateTime? deadline = null)
    {
        if (deadline == null && !HostWake.Ensure())
        {
            return ("未能通过控制台或登录任务唤起后台服务，请检查后台常驻设置。", true);
        }

        string raw;
        try
        {
            raw = new IpcClient { ClientName = caller, DeadlineUtc = deadline }.SendRaw(command, arguments);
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
        if (!HostWake.Ensure())
        {
            return ("未能通过控制台或登录任务唤起后台服务，请检查后台常驻设置。", true);
        }

        var raw = new IpcClient { ClientName = caller }.SendRaw(Commands.Status);
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;

        var state = Str(root, "state") ?? "?";
        var sessionId = Int(root, "childSessionId") ?? 0;
        var standby = Bool(root, "backgroundHost") && state is "Idle" or "LoggedOff";
        var text = new StringBuilder();
        text.Append(state switch
        {
            "Running" => $"会话在跑（子会话 {sessionId}），可以开始操作。",
            "LoggingOff" => "正在注销分身，后台服务将继续待命。",
            _ when standby && sessionId > 0 => $"后台服务待命，分身 {sessionId} 仍存在。可继续使用或明确注销。",
            _ when standby => "后台服务待命。直接调用 agentdesk_screenshot 或 agentdesk_windows 即可启动分身，任务完成后用 agentdesk_logoff 注销。",
            "Enabling" or "Connecting" or "WaitingForSession" or "Ready" or "Launching" => $"会话正在准备（{state}），稍等一下再动手。",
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
                .Append("先别发输入命令：截图、看窗口、读作业输出照常可用，等他交回；")
                .Append("交回时回执会写清他动了多久、改了哪些窗口和控件，照着重新看一遍再继续。")
                .Append("确认人已经走开，再用 agentdesk_takeover {release:true} 拿回来。");

            var takeoverId = Str(root, "takeoverId");
            if (!string.IsNullOrWhiteSpace(takeoverId))
            {
                text.Append($"\n这次接管编号 {takeoverId}，详情：agentdesk_takeover {{action:\"report\", id:\"{takeoverId}\"}}。");
            }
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

        var downs = !standby && state is not "Running";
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

        // 每个工具都能顺手带一个「署名」。客户端不一定在 initialize 里老实报名字，
        // 也常常认不出父进程链，带上 who 就能让控制台显示得更准。不传就当没说，不影响任何行为。
        props["who"] = new Dictionary<string, object>
        {
            ["type"] = "string",
            ["description"] = "署名：告诉控制台你是谁，例如「豆包 · 整理表格」。第一次带上就行，之后这个进程都沿用；认不出调用方时，控制台只会显示「MCP 客户端」。",
        };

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
