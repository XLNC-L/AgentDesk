using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDesk.Core.Contract;

namespace AgentDesk.Mcp;

/// <summary>
/// MCP（Model Context Protocol）服务：stdio 上一条一条走 JSON-RPC，
/// 把 AgentDesk 的动作能力包成工具交给 MCP 客户端（Claude Code、Cursor 等）。
/// <para>
/// stdout 只准出现协议消息 —— 任何诊断都走 stderr，否则客户端解析会炸。
/// </para>
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string _caller = UnnamedCaller;

    /// <summary>认不出来时统一显示这个，一眼就能看出"这条命令没人署名"。</summary>
    private const string UnnamedCaller = "MCP 客户端（未自报名字）";

    /// <summary>上一次自报的名字。MCP 客户端有时每条命令都起一个新进程，不落盘每次都得重报。</summary>
    private static string CallerFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk",
        "mcp-caller.txt");

    private static bool HasName => !string.Equals(_caller, UnnamedCaller, StringComparison.Ordinal);

    /// <summary>
    /// 客户端在 initialize 里自报的名字（<c>clientInfo.name</c>）。
    /// 这是协议规定的字段，比启动时猜的父进程链准：猜不出来时控制台就只剩「MCP 客户端」。
    /// </summary>
    private static string? _selfReported;

    private static int Main(string[] args)
    {
        var encoding = new UTF8Encoding(false);
        var output = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true };
        var input = new StreamReader(Console.OpenStandardInput(), encoding);

        // MCP 进程是被客户端直接拉起来的，父进程就是它；认出来才能让控制台显示真名，
        // 而不是一律"未知的 MCP 客户端"。认不出也没关系：initialize 里客户端会自报名字。
        var startup = ClientDetector.Identify(null);
        _caller = startup.Name ?? UnnamedCaller;

        // 认不出来时沿用上一次自报的名字：MCP 客户端常常每条命令起一个新进程，
        // 只存在内存里的话"报过一次"等于没报。
        if (startup.Name is null)
        {
            var saved = LoadSavedCaller();
            if (!string.IsNullOrWhiteSpace(saved))
            {
                _caller = saved!;
            }
        }

        Log($"启动 pid={Environment.ProcessId} caller={_caller}（{startup.Source}）");

        string? line;
        while ((line = input.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var handled = Handle(line, out var response);
                if (handled && response is not null)
                {
                    output.WriteLine(response);
                }
            }
            catch (Exception ex)
            {
                Log("处理出错：" + ex);
                output.WriteLine(Error(null, -32603, "服务内部出错：" + ex.Message));
            }
        }

        Log("stdin 关闭，退出");
        return 0;
    }

    /// <summary>
    /// 用客户端在 <c>initialize</c> 里自报的 <c>clientInfo.name</c> 当调用方名字。
    /// <para>
    /// 启动时猜父进程链只是兜底：MCP 服务端常被 <c>node</c> / <c>npx</c> 拉起来，
    /// 猜不出来就只剩「MCP 客户端」，控制台上看不出现在是谁在操作。
    /// 自报字段是协议规定要带的，只要客户端老实填，就能显示成 Claude Code / Cursor / 豆包 这些。
    /// </para>
    /// </summary>
    private static void IdentifyFromInitialize(JsonElement? parameters)
    {
        if (parameters?.TryGetProperty("clientInfo", out var info) != true
            || info.ValueKind != JsonValueKind.Object
            || !info.TryGetProperty("name", out var nameValue)
            || nameValue.GetString() is not { } raw
            || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        _selfReported = raw.Trim();
        _caller = ClientDetector.Normalize(_selfReported);
        Log($"initialize 自报 clientInfo.name=「{_selfReported}」→ 调用方显示 {_caller}");
    }

    /// <summary>
    /// 换一个调用方名字，并落盘。
    /// <para>
    /// 名字会跟着每一条 IPC 走到 Host：控制台顶栏按它显示"谁在操作"，
    /// 审计日志和接管记录也按它记账。所以只认第一个说得清的名字，别让后面的空值盖掉。
    /// </para>
    /// </summary>
    private static void SetCaller(string raw, string source)
    {
        // 自己报的名字照原样用，不做品牌归并：「豆包 · 整理表格」比一个光秃秃的「豆包」有用得多。
        // 归并只对 initialize 里的 clientInfo.name 做（那是客户端程序的 id，不是这次任务的身份）。
        var normalized = raw.Trim();
        if (normalized.Length == 0)
        {
            return;
        }

        if (normalized.Length > 40)
        {
            normalized = normalized[..40];
        }

        if (string.Equals(normalized, _caller, StringComparison.Ordinal))
        {
            return;
        }

        _caller = normalized;
        Log($"{source} 署名：「{raw.Trim()}」→ {_caller}");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CallerFile)!);
            File.WriteAllText(CallerFile, _caller);
        }
        catch (Exception)
        {
            // 记不住只是下次要重报，不影响这条命令。
        }
    }

    private static string? LoadSavedCaller()
    {
        try
        {
            return File.Exists(CallerFile) ? File.ReadAllText(CallerFile).Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool Handle(string line, out string? response)
    {        response = null;
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;

        var method = root.TryGetProperty("method", out var methodValue) ? methodValue.GetString() : null;
        JsonElement? id = root.TryGetProperty("id", out var idValue) ? idValue : null;

        if (method is null)
        {
            // 客户端回过来的响应（我们没有发出请求，忽略）。
            return false;
        }

        // 通知（没有 id）不需要回话。
        if (id is null)
        {
            return false;
        }

        var parameters = root.TryGetProperty("params", out var paramsValue) ? paramsValue : (JsonElement?)null;

        if (method == "initialize")
        {
            // 必须在回 initialize 之前认：客户端的一切调用都在它之后。
            IdentifyFromInitialize(parameters);
        }

        response = method switch
        {
            "initialize" => Ok(id, new
            {
                protocolVersion = parameters?.TryGetProperty("protocolVersion", out var version) == true
                    ? version.GetString()
                    : "2025-06-18",
                capabilities = new { tools = new { } },
                serverInfo = new { name = "agentdesk", version = "1.0.0" },
                instructions = Instructions,
            }),
            "tools/list" => Ok(id, new { tools = Tools.Definitions }),
            "tools/call" => CallTool(id, parameters),
            "ping" => Ok(id, new { }),
            _ => Error(id, -32601, $"不认识的方法：{method}"),
        };

        return true;
    }

    private const string Instructions =
        "这台机器上有一个 Windows 子会话（「桌面分身」），你在里面操作不会抢走人的前台焦点。"
        + "后台待命时直接调用截图或窗口工具就能唤起分身。任务完成时保存结果，确认没有人工接管、他人使用或未完作业，主动调用 agentdesk_logoff {allowDangerous:true} 注销本次唤起的分身，保留后台服务。用户要求保留时不注销。"
        + "第一步先 agentdesk_who {name:\"你的名字\"} 报上你是谁（模型名 + 这次干什么，例如「豆包 · 整理表格」）："
        + "控制台顶栏和审计日志都按这个名字显示。没报名字时，点击 / 输入 / 启动这类动作会被拒，只读命令照常。"
        + "也可以在任何一条命令里带 who 参数临时署名。"
        + "所有坐标都是子会话桌面的像素，左上角 (0,0)。"
        + "先 agentdesk_screenshot 或 agentdesk_windows 看清楚再动手；截图默认缩到 1280 宽，"
        + "图上的点要乘 (desktopWidth / width) 才是真坐标，回执里写了实际缩放。"
        + "动完手用 agentdesk_screenshot 或 agentdesk_uia 确认结果，别假设成功。"
        + "人随时可能接手：动手前先 agentdesk_status，看到「人工正在操作」就停手观察——"
        + "截图、看窗口、读作业输出都还能用，但别发点击输入，也别反复重试同一条被拒的命令。"
        + "人交回之后回执会写清他动了多久、开了/关了哪些窗口、改了哪些控件值，"
        + "照着重新看一眼当前状态再继续，不要拿接手前的画面接着点。"
        + "多个 agent 共用这台机器时，动手前用 agentdesk_lease {action:\"acquire\"} 租座位，"
        + "干久了 renew，干完 release；只读命令不用租。一个人用可以不管这条。"
        + "自绘界面（Electron、QQ NT、游戏面板）UIA 是空的，改用 agentdesk_find_click："
        + "它认字后点这几个字自己的中心，不猜坐标；目标窗口不在前台会拒点，要它自动切前台就带 autoActivate=true。"
        + "返回 ok=false 时 message 已经写明原因和下一步，照它说的做，别反复重试同一条。";

    /// <summary>上一次查到的"人在操作"状态，每次工具调用前刷一次（1 秒缓存），写进回执最前面。</summary>
    private static bool _humanPaused;
    private static int _humanLeftSeconds;
    private static string? _humanTakeoverId;
    private static long _humanCheckedAt;

    /// <summary>
    /// 已经提示过的接管编号，同一个不再提醒第二次。
    /// 存在磁盘上：MCP 客户端常常每条命令起一个新进程，只放内存里的话
    /// 「同一 id 只提示一次」等于没做，实测能连提示 3 次。
    /// </summary>
    private static string? _seenTakeoverId = LoadSeenTakeover();

    private static string SeenTakeoverFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk",
        "mcp-seen-takeover.txt");

    private static string? LoadSeenTakeover()
    {
        try
        {
            return File.Exists(SeenTakeoverFile) ? File.ReadAllText(SeenTakeoverFile).Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void SaveSeenTakeover(string id)
    {
        try
        {
            var folder = Path.GetDirectoryName(SeenTakeoverFile);
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            File.WriteAllText(SeenTakeoverFile, id);
        }
        catch (Exception)
        {
            // 记不住就退化成"进程内去重"，不影响主流程。
        }
    }

    /// <summary>人操作完走开、交还回执没能送出去的那段，留到下一次工具调用时说一次。</summary>
    private static string? _missedHumanNote;

    /// <summary>
    /// 问一次 Host：人现在是不是占着座位。
    /// <para>
    /// 一秒钟最多问一次：agent 连着发命令时不该每条都多一次 IPC 往返。
    /// 人一旦接手，agent 下一步不管是截图还是被拒的点击，都会先看到「先观察」这句话——
    /// 连接不断、上下文不丢，只是把它的手按住。
    /// </para>
    /// </summary>
    private static void RefreshHumanPause()
    {
        var now = Environment.TickCount64;
        if (now - _humanCheckedAt < 1000)
        {
            return;
        }

        _humanCheckedAt = now;
        try
        {
            if (!IpcClient.IsHostRunning())
            {
                _humanPaused = false;
                return;
            }

            var status = new IpcClient { ClientName = _caller }.Send<StatusDto>(Commands.Status);
            _humanPaused = status?.Paused == true;
            _humanTakeoverId = status?.TakeoverId;
            _humanLeftSeconds = status is null
                ? 0
                : Math.Max(0, (int)((status.OwnerUntilUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000));

            NoticeMissedTakeover(status);
        }
        catch (Exception)
        {
            // 查不到就当没人接手：真正的拦截在 Host 那边，这里只是提示。
            _humanPaused = false;
        }
    }

    /// <summary>
    /// 人操作完就走开时，交还回执是发给控制台的，agent 一条都收不到。
    /// 这里把「刚结束的那次接管」补进它下一次的工具回执，免得它按旧画面继续点。
    /// <para>
    /// 只认十分钟以内的：MCP 进程重启时看到的是历史记录，几小时前的事没必要拿出来吓它。
    /// </para>
    /// </summary>
    private static void NoticeMissedTakeover(StatusDto? status)
    {
        var id = status?.LastTakeoverId;
        if (status is null || string.IsNullOrWhiteSpace(id) || id == _seenTakeoverId)
        {
            return;
        }

        _seenTakeoverId = id;
        SaveSeenTakeover(id);

        var endedAt = status.LastTakeoverEndedAtUnixMs;
        var ageMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - endedAt;
        if (endedAt <= 0 || ageMs < 0 || ageMs > 10 * 60 * 1000)
        {
            return;
        }

        var who = status.LastTakeoverAuto ? "他自己在画面上动的手" : "手动接管";
        var held = status.LastTakeoverSeconds > 0
            ? $"他操作了 {status.LastTakeoverSeconds} 秒"
            : "他没动手（座位挂着到期就交回了）";
        _missedHumanNote = $"⚠ 画面刚被人接手过（{who}）：{held}，接管编号 {id}。\n"
            + $"改动：{status.LastTakeoverNote ?? "（没记到具体改动）"}\n"
            + $"动手前先用 agentdesk_screenshot（或 agentdesk_windows）看一眼现在的画面，别按你以为的旧状态继续点；"
            + $"要看细节：agentdesk_takeover {{action:\"report\", id:\"{id}\"}}。";
    }


    private static string CallTool(JsonElement? id, JsonElement? parameters)
    {
        if (parameters is null
            || !parameters.Value.TryGetProperty("name", out var nameValue)
            || nameValue.GetString() is not { } name)
        {
            return Error(id, -32602, "tools/call 缺 name");
        }

        var arguments = parameters.Value.TryGetProperty("arguments", out var argsValue)
            ? argsValue
            : default;

        // 每条命令都能顺手署名：带一次，这个进程后面都按这个名字记。
        if (Tools.DeclaredWho(arguments) is { } declared)
        {
            SetCaller(declared, "工具参数 who");
        }

        // 「我是谁」不进 Tools：它要改的是这个进程的身份，不是往子会话发命令。
        if (name == "agentdesk_who")
        {
            var wanted = StrArg(arguments, "name");
            if (!string.IsNullOrWhiteSpace(wanted))
            {
                SetCaller(wanted!, "agentdesk_who");
            }

            var who = HasName
                ? $"现在被认成「{_caller}」。控制台顶栏、审计日志、接管记录都按这个名字显示。\n"
                  + "要换名字再调一次 agentdesk_who {name:\"...\"}；每条命令带 who 也能临时改。"
                : "还没报名字。控制台只能显示「MCP 客户端（未自报名字）」，事后没人知道是谁动的手。\n"
                  + "随手写一个，例如 agentdesk_who {name:\"豆包 · 整理表格\"}；报过一次，这个进程后面都用它。";
            return Ok(id, new
            {
                content = new[] { new { type = "text", text = who } },
                isError = !HasName,
            });
        }

        // 动手类命令必须先署名：这是"要求操作者报名字再操作"的落地。
        // 只读命令不拦，先看一眼状态、截张图不需要报家门。
        if (!HasName && Tools.NeedsSignature(name))
        {
            var gate = "⚠ 还没报名字，这条没执行。\n"
                       + "先调 agentdesk_who {name:\"你的名字\"}（例如「豆包 · 整理表格」），"
                       + "或者在这条命令里带上 who:\"你的名字\"，名字会显示在控制台顶栏和审计日志里。\n"
                       + $"刚才要执行的是 {name}；报完名字再发一次就行，状态没变，不用重新截图。";
            return Ok(id, new
            {
                content = new[] { new { type = "text", text = gate } },
                isError = true,
            });
        }

        string text;
        var failed = false;
        try
        {
            (text, failed) = Tools.Run(name, arguments, _caller);
        }
        catch (Exception ex)
        {
            Log($"工具 {name} 抛异常：" + ex);
            text = "调用失败：" + ex.Message;
            failed = true;
        }

        // 每条工具回执末尾带上"你现在被认成谁"，客户端第一次用就能发现署名不对。
        text = text.TrimEnd() + "\n\n调用方  " + _caller
               + (HasName ? string.Empty : "（还没报名字：调 agentdesk_who 报一次，控制台就显示你的名字）");

        // 人被接管中：把"先观察"放在最前面，agent 一定会读到。
        RefreshHumanPause();
        if (_humanPaused)
        {
            text = $"⏸ 人正在操作画面（还剩 {_humanLeftSeconds} 秒自动交回"
                   + (_humanTakeoverId is null ? "）" : $"，接管 {_humanTakeoverId}）")
                   + "。先观察，别发点击/输入；交回后回执会写清他改了什么。\n\n" + text;
        }
        else if (_missedHumanNote is { } missed)
        {
            // 人已经走了，交还回执谁也没收到：在这里补给他一次，然后作废。
            text = missed + "\n\n" + text;
            _missedHumanNote = null;
        }

        return Ok(id, new
        {
            content = new[] { new { type = "text", text } },
            isError = failed,
        });
    }

    private static string Ok(JsonElement? id, object result) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id?.Clone(), result }, Json);

    private static string Error(JsonElement? id, int code, string message) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = id?.Clone(),
            error = new { code, message },
        }, Json);

    private static string? StrArg(JsonElement arguments, string key) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static void Log(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "mcp.log"),
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {message}\n",
                new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // 日志写不进去不影响协议。
        }
    }
}
