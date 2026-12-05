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

    private static string _caller = "MCP 客户端";

    private static int Main(string[] args)
    {
        var encoding = new UTF8Encoding(false);
        var output = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true };
        var input = new StreamReader(Console.OpenStandardInput(), encoding);

        // MCP 进程是被客户端直接拉起来的，父进程就是它；认出来才能让控制台显示真名，
        // 而不是一律"未知的 MCP 客户端"。
        _caller = ClientDetector.Identify(null).Name ?? "MCP 客户端";
        Log($"启动 pid={Environment.ProcessId} caller={_caller}（{ClientDetector.Identify(null).Source}）");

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

    private static bool Handle(string line, out string? response)
    {
        response = null;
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
        }
        catch (Exception)
        {
            // 查不到就当没人接手：真正的拦截在 Host 那边，这里只是提示。
            _humanPaused = false;
        }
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
        text = text.TrimEnd() + "\n\n调用方  " + _caller;

        // 人被接管中：把"先观察"放在最前面，agent 一定会读到。
        RefreshHumanPause();
        if (_humanPaused)
        {
            text = $"⏸ 人正在操作画面（还剩 {_humanLeftSeconds} 秒自动交回"
                   + (_humanTakeoverId is null ? "）" : $"，接管 {_humanTakeoverId}）")
                   + "。先观察，别发点击/输入；交回后回执会写清他改了什么。\n\n" + text;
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
