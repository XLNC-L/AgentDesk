using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Host.Gateway;

/// <summary>
/// 给非 C# 的调用方（curl、Python、网页 fetch）开的环回 HTTP 口，命令集和 IPC 完全一样。
/// <para>
/// 为什么自己写而不是用 HttpListener：提权进程注册 URL ACL 会牵扯权限和机器状态，
/// 而这里只需要"一行请求头 + 一段 JSON"，环回 TCP 上跑最简 HTTP/1.1 足够，还少一个依赖。
/// 只绑 127.0.0.1，且每个请求都要令牌。
/// </para>
/// </summary>
internal sealed class HttpGateway
{
    private const int FirstPort = 8765;
    private const int PortTries = 10;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private readonly Func<string, JsonElement, string?, string> _dispatch;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;

    /// <summary>REST 那边用短名字（/api/click 比 /api/agentClick 顺眼），到 Host 里换回 IPC 命令名。</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["click"] = Commands.AgentClick,
        ["doubleclick"] = Commands.AgentClick,
        ["rightclick"] = Commands.AgentClick,
        ["drag"] = Commands.AgentDrag,
        ["move"] = Commands.AgentMove,
        ["wheel"] = Commands.AgentWheel,
        ["type"] = Commands.AgentType,
        ["key"] = Commands.AgentKey,
        ["clipboard-get"] = Commands.AgentClipboardGet,
        ["clipboard"] = Commands.AgentClipboardGet,
        ["clipboard-set"] = Commands.AgentClipboardSet,
        ["capture"] = Commands.AgentCapture,
        ["windows"] = Commands.AgentWindows,
        ["uia"] = Commands.AgentUia,
        ["shell"] = Commands.AgentShell,
        ["push"] = Commands.PushFile,
        ["pull"] = Commands.PullFile,
        ["uia-click"] = Commands.AgentUiaClick,
        ["uiaClick"] = Commands.AgentUiaClick,
        ["wait-uia"] = Commands.AgentWaitUia,
        ["annotated"] = Commands.AgentCaptureAnnotated,
        ["window"] = Commands.AgentWindow,
        ["keep-awake"] = Commands.AgentKeepAwake,
        ["watchdog"] = Commands.Watchdog,
        ["ps"] = Commands.AgentPs,
        ["kill"] = Commands.AgentKill,
        ["uia-set"] = Commands.AgentUiaSet,
        ["job-run"] = Commands.AgentJobRun,
        ["job-list"] = Commands.AgentJobList,
        ["job-output"] = Commands.AgentJobOutput,
        ["job-cancel"] = Commands.AgentJobCancel,
        ["display"] = Commands.AgentDisplay,
    };

    private static readonly HashSet<string> DirectCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        Commands.Status, Commands.Start, Commands.Snapshot, Commands.WatchMode, Commands.Logoff,
        Commands.Shutdown, Commands.Takeover, Commands.Audit,
        Commands.AgentStatus, Commands.AgentCapture, Commands.AgentMove, Commands.AgentClick, Commands.AgentDrag,
        Commands.AgentWheel, Commands.AgentType, Commands.AgentKey, Commands.AgentWindows, Commands.AgentUia,
        Commands.AgentShell, Commands.AgentClipboardGet, Commands.AgentClipboardSet, Commands.PushFile,
        Commands.PullFile, Commands.AgentUiaClick, Commands.AgentWaitUia, Commands.AgentCaptureAnnotated,
        Commands.AgentWindow, Commands.AgentKeepAwake, Commands.Watchdog,
        Commands.AgentPs, Commands.AgentKill, Commands.AgentUiaSet,
        Commands.AgentJobRun, Commands.AgentJobList, Commands.AgentJobOutput, Commands.AgentJobCancel,
        Commands.AgentDisplay, Commands.Lease, Commands.Occupant,
    };

    public HttpGateway(Func<string, JsonElement, string?, string> dispatch, Action<string> log)
    {
        _dispatch = dispatch;
        _log = log;
    }

    public HttpEndpoint Endpoint { get; private set; } = new(0, string.Empty);

    public void Start()
    {
        TcpListener? listener = null;
        var port = FirstPort;
        for (var i = 0; i < PortTries; i++)
        {
            try
            {
                var candidate = new TcpListener(IPAddress.Loopback, FirstPort + i);
                candidate.Start();
                listener = candidate;
                port = FirstPort + i;
                break;
            }
            catch (SocketException)
            {
                // 端口被别的东西占着，换下一个。
            }
        }

        if (listener is null)
        {
            _log($"HTTP 口没起来：{FirstPort}..{FirstPort + PortTries - 1} 都被占用");
            return;
        }

        _listener = listener;
        Endpoint = new HttpEndpoint(port, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)));
        HttpEndpointStore.Save(Endpoint);
        _log($"HTTP 口 {Endpoint.BaseUrl}");

        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log("HTTP 接入失败：" + ex.Message);
                    continue;
                }

                _ = Task.Run(() => Handle(client));
            }
        });
    }

    public void Stop()
    {
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch (Exception)
        {
            // 关监听失败没有副作用。
        }

        HttpEndpointStore.Delete();
    }

    private void Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 15000;
                using var stream = client.GetStream();

                var head = ReadHead(stream);
                if (head is null)
                {
                    Write(stream, 400, Error("请求读不出来"));
                    return;
                }

                var (method, target, headers) = head.Value;

                if (headers.TryGetValue("expect", out var expect)
                    && expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                {
                    var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                    stream.Write(cont, 0, cont.Length);
                }

                var body = ReadBody(stream, headers);
                var (path, query) = Split(target);

                if (path is "/health" or "/healthz")
                {
                    Write(stream, 200, JsonSerializer.Serialize(new { ok = true, name = "AgentDesk" }, Json));
                    return;
                }

                if (path is "/" or "/help" or "/api")
                {
                    Write(stream, 200, Describe());
                    return;
                }

                if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                {
                    Write(stream, 404, Error($"没有这个地址：{path}。命令都挂在 /api/<命令> 下面，先 GET / 看清单。"));
                    return;
                }

                var token = query.GetValueOrDefault("token")
                            ?? headers.GetValueOrDefault("x-agentdesk-token");
                if (!string.Equals(token, Endpoint.Token, StringComparison.Ordinal))
                {
                    Write(stream, 401, Error("令牌不对或没带。地址形如 " + Endpoint.BaseUrl
                                             + "/api/status?token=<令牌>，令牌在 %LOCALAPPDATA%\\AgentDesk\\http.endpoint 里。"));
                    return;
                }

                var command = path["/api/".Length..].Trim('/');
                if (command.Length == 0)
                {
                    Write(stream, 400, Error("没说要做哪个命令。GET / 看清单。"));
                    return;
                }

                var ipcCommand = Aliases.TryGetValue(command, out var mapped) ? mapped : command;
                if (!DirectCommands.Contains(ipcCommand))
                {
                    Write(stream, 400, Error($"没有「{command}」这个命令。可用："
                                             + string.Join("、", Aliases.Keys.OrderBy(k => k))
                                             + "，以及 " + Commands.Status + " / " + Commands.Takeover
                                             + " / " + Commands.Audit + " / " + Commands.WatchMode
                                             + " / " + Commands.Logoff + " / " + Commands.Start + "。"));
                    return;
                }

                var caller = query.GetValueOrDefault("client")
                             ?? headers.GetValueOrDefault("x-agentdesk-client")
                             ?? "HTTP 调用方";

                // GET 把查询串当参数，POST 用 JSON body。
                string argumentsJson;
                if (method == "POST" || method == "PUT")
                {
                    argumentsJson = string.IsNullOrWhiteSpace(body) ? "{}" : body;
                }
                else
                {
                    var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in query)
                    {
                        if (pair.Key is "token" or "client")
                        {
                            continue;
                        }

                        args[pair.Key] = int.TryParse(pair.Value, out var number) ? number : pair.Value;
                    }

                    argumentsJson = JsonSerializer.Serialize(args, Json);
                }

                string normalized;
                try
                {
                    normalized = NormalizeArguments(command, argumentsJson);
                }
                catch (JsonException ex)
                {
                    Write(stream, 400, Error("参数不是合法 JSON：" + ex.Message));
                    return;
                }

                string response;
                using (var parsed = JsonDocument.Parse(normalized))
                {
                    response = _dispatch(ipcCommand, parsed.RootElement, caller);
                }

                Write(stream, 200, response);
            }
            catch (Exception ex)
            {
                _log("HTTP 处理出错：" + ex.Message);
                try
                {
                    using var stream = client.GetStream();
                    Write(stream, 500, Error("服务内部出错：" + ex.Message));
                }
                catch (Exception)
                {
                    // 连回话都发不出去就算了。
                }
            }
        }
    }

    /// <summary>把 REST 叫法翻译成 IPC 参数名，省得调用方去记内部字段。</summary>
    private static string NormalizeArguments(string command, string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return json;
        }

        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        var changed = false;

        if (command.Equals("shell", StringComparison.OrdinalIgnoreCase))
        {
            if (node.TryGetPropertyValue("waitMs", out var waitMs) && waitMs is not null
                && !node.ContainsKey("wait"))
            {
                node["wait"] = waitMs.DeepClone();
                changed = true;
            }
        }

        if (command.Equals("rightclick", StringComparison.OrdinalIgnoreCase))
        {
            node["button"] = "right";
            changed = true;
        }

        if (command.Equals("doubleclick", StringComparison.OrdinalIgnoreCase))
        {
            node["clicks"] = 2;
            changed = true;
        }

        return changed ? node.ToJsonString() : json;
    }

    /// <summary>GET / 的内容：怎么调、坐标怎么算、有哪些命令 —— 让调用方不用另找文档。</summary>
    private string Describe()
    {
        var commands = new[]
        {
            new { name = "status", how = "GET /api/status?token=…", what = "会话状态、谁在操作、控制权归谁、排队几个" },
            new { name = "capture", how = "POST /api/capture {\"maxWidth\":1280}", what = "抓子会话画面，回图片路径和尺寸、缩放比" },
            new { name = "windows", how = "GET /api/windows", what = "顶层窗口清单（handle/pid/class/title）" },
            new { name = "uia", how = "POST /api/uia {\"window\":\"记事本\",\"depth\":5}", what = "控件树：类型、名字、矩形、可用动作" },
            new { name = "click", how = "POST /api/click {\"x\":100,\"y\":200,\"button\":\"left\",\"clicks\":1}", what = "点击；clicks=2 是双击，button=right 是右键" },
            new { name = "drag", how = "POST /api/drag {\"fromX\":10,\"fromY\":20,\"toX\":300,\"toY\":400,\"steps\":24}", what = "按住拖过去（分步移动，很多程序认这个）" },
            new { name = "move", how = "POST /api/move {\"x\":100,\"y\":200}", what = "移动指针" },
            new { name = "wheel", how = "POST /api/wheel {\"x\":100,\"y\":200,\"delta\":-120}", what = "滚轮，正数向上" },
            new { name = "type", how = "POST /api/type {\"text\":\"你好\"}", what = "输入文字" },
            new { name = "key", how = "POST /api/key {\"keys\":\"Ctrl+S\"}", what = "组合键" },
            new { name = "clipboard-get", how = "GET /api/clipboard-get", what = "读剪贴板" },
            new { name = "clipboard-set", how = "POST /api/clipboard-set {\"text\":\"…\"}", what = "写剪贴板" },
            new { name = "pushFile", how = "POST /api/pushFile {\"from\":\"C:\\\\x.txt\",\"to\":\"C:\\\\Users\\\\…\\\\Desktop\"}", what = "把本机文件放进子会话能访问的位置" },
            new { name = "shell", how = "POST /api/shell {\"path\":\"notepad.exe\",\"arguments\":\"\",\"waitMs\":3000}", what = "起程序；waitMs>0 等它退出并回退出码和输出" },
            new { name = "takeover", how = "POST /api/takeover {\"seconds\":120,\"reason\":\"…\"} 或 {\"released\":true}", what = "把控制权交给人工 N 秒（到点自动交回），或立刻交回" },
            new { name = "audit", how = "GET /api/audit?tail=20", what = "最近谁做了什么" },
            new { name = "watchMode", how = "POST /api/watchMode {\"enabled\":true}", what = "只读模式：输入命令一律被拒" },
            new { name = "lease", how = "POST /api/lease {\"action\":\"acquire\",\"ttl\":120}", what = "座位租约：acquire / renew / release / status，多个 agent 共用一个会话时用" },
            new { name = "occupant", how = "GET /api/occupant", what = "谁占着子会话（加载 RDP 控件的第三方进程：pid / 名字 / 会话 / 路径）" },
            new { name = "ps", how = "GET /api/ps", what = "子会话里的进程清单" },
            new { name = "kill", how = "POST /api/kill {\"pid\":1234}", what = "结束子会话里的进程（系统关键进程与 Agent 自身会被拒）" },
            new { name = "uia-click", how = "POST /api/uia-click {\"name\":\"保存\"}", what = "按控件点，不靠坐标" },
            new { name = "uia-set", how = "POST /api/uia-set {\"name\":\"用户名\",\"value\":\"admin\"}", what = "直接往控件里写值，写完回读校验" },
            new { name = "window", how = "POST /api/window {\"title\":\"记事本\",\"action\":\"maximize\"}", what = "管窗口：activate / maximize / minimize / restore / close / move" },
            new { name = "job-run", how = "POST /api/job-run {\"path\":\"cmd.exe\",\"arguments\":\"/c dir\"}", what = "后台作业：run / list / output / cancel 四个口" },
            new { name = "display", how = "POST /api/display {\"width\":1280,\"height\":720}", what = "读/改子会话分辨率；{\"reset\":true} 改回默认" },
            new { name = "pull", how = "POST /api/pull {\"from\":\"C:\\\\Users\\\\…\\\\a.txt\"}", what = "把子会话里的文件取回本机" },
        };

        return JsonSerializer.Serialize(new
        {
            name = "AgentDesk 桌面分身",
            baseUrl = Endpoint.BaseUrl,
            auth = "每个请求带 ?token=<令牌>（或头 X-AgentDesk-Token）。令牌在 %LOCALAPPDATA%\\AgentDesk\\http.endpoint。",
            caller = "带头 X-AgentDesk-Client: 你的名字（或 ?client=）。不带就记成「HTTP 调用方」。",
            coordinate = new[]
            {
                "所有坐标都是子会话桌面的像素，左上角 (0,0)。",
                "capture 默认缩到 1280 宽返回，图上量到的点要乘 (desktopWidth / width) 才是 x/y；capture 的回执里写了实际缩放，按那个算。",
                "要原尺寸图就传 {\"maxWidth\":0}。",
                "不确定点哪儿时先用 uia 拿控件矩形，比看图猜稳。",
            },
            behaviour = new[]
            {
                "动了手就用 capture 或 uia 确认结果，别假设成功。",
                "返回里 ok=false 时 message 已写明原因和下一步；照它说的做，不要反复重试同一条。",
                "人工接管期间会被拒（回执里有剩余秒数）；要抢就等，或用 takeover {\"released\":true}。",
                "任务完成后保存结果，确认无人接管、没有其他人使用或未完成作业，主动 POST /api/logoff 并传 allowDangerous=true 注销本次唤起的分身。用户要求保留时除外。",
                "logoff、shutdown、往系统目录投文件、跑脚本默认被拒，确实要做加 allowDangerous:true。",
            },
            commands,
        }, Json);
    }

    private static string Error(string message) =>
        JsonSerializer.Serialize(new { ok = false, message }, Json);

    private static (string Method, string Target, Dictionary<string, string> Headers)? ReadHead(NetworkStream stream)
    {
        var buffer = new List<byte>(1024);
        var one = new byte[1];
        while (true)
        {
            var read = stream.Read(one, 0, 1);
            if (read <= 0)
            {
                return buffer.Count == 0 ? null : null;
            }

            buffer.Add(one[0]);
            if (buffer.Count >= 4
                && buffer[^1] == (byte)'\n' && buffer[^2] == (byte)'\r'
                && buffer[^3] == (byte)'\n' && buffer[^4] == (byte)'\r')
            {
                break;
            }

            if (buffer.Count > 64 * 1024)
            {
                return null;
            }
        }

        var text = Encoding.UTF8.GetString(buffer.ToArray());
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        var parts = lines[0].Split(' ');
        if (parts.Length < 2)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        return (parts[0].ToUpperInvariant(), parts[1], headers);
    }

    private static string ReadBody(NetworkStream stream, Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("content-length", out var raw) || !int.TryParse(raw, out var length) || length <= 0)
        {
            return string.Empty;
        }

        // 请求体不该太大：一张截图的 base64 也就几兆，超过 8 MB 直接当异常。
        length = Math.Min(length, 8 * 1024 * 1024);
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = stream.Read(buffer, offset, length - offset);
            if (read <= 0)
            {
                break;
            }

            offset += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, offset);
    }

    private static (string Path, Dictionary<string, string> Query) Split(string target)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mark = target.IndexOf('?');
        if (mark < 0)
        {
            return (target, query);
        }

        var path = target[..mark];
        foreach (var pair in target[(mark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                query[Uri.UnescapeDataString(pair)] = string.Empty;
            }
            else
            {
                query[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            }
        }

        return (path, query);
    }

    private static void Write(NetworkStream stream, int status, string body)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var reason = status switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            _ => "Internal Server Error",
        };

        var head = "HTTP/1.1 " + status + " " + reason + "\r\n"
                   + "Content-Type: application/json; charset=utf-8\r\n"
                   + "Content-Length: " + payload.Length + "\r\n"
                   + "Connection: close\r\n"
                   + "Access-Control-Allow-Origin: *\r\n"
                   + "Access-Control-Allow-Headers: *\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }
}
