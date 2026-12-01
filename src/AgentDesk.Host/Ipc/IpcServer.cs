using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core;
using AgentDesk.Core.Contract;
using AgentDesk.Host.Agent;
using AgentDesk.Host.Safety;
using AgentDesk.Session;
using AgentDesk.Session.Interop;

namespace AgentDesk.Host.Ipc;

/// <summary>
/// 命令通道：环回 TCP + 一次性令牌。
/// <para>
/// 不用命名管道的原因见 <see cref="IpcEndpointStore"/>：提权进程创建的管道，
/// 普通权限客户端会被完整性级别策略挡住。
/// </para>
/// </summary>
internal sealed class IpcServer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly SessionController _controller;
    private readonly AgentChannel _agent;
    private readonly Action<string> _log;
    private readonly Action _shutdown;
    private readonly string _shotDirectory;
    private readonly CancellationTokenSource _cts = new();
    private readonly EnvironmentProbe _probe = new();
    private TcpListener? _listener;
    private string _token = string.Empty;
    private Task? _loop;
    private volatile bool _watchMode;

    private readonly AuditLog _audit;

    /// <summary>控制权租约到期时刻（UTC ticks）。大于当前时刻就表示"人在操作"。</summary>
    private long _ownerUntilTicks;

    private string? _ownerReason;

    /// <summary>输入类命令的排队锁：多个 agent 同时点击时按顺序来，别把两串动作搅在一起。</summary>
    private readonly SemaphoreSlim _inputGate = new(1, 1);

    /// <summary>正在等这把锁的命令数，status 会报出去。</summary>
    private int _queued;

    /// <summary>纯粹的查询类命令：不算"agent 干了什么"，不参与最近动态。</summary>
    private static readonly HashSet<string> QueryCommands = new(StringComparer.Ordinal)
    {
        Commands.Status,
        Commands.AgentStatus,
        Commands.Environment,
        Commands.EnvironmentPlan,
        Commands.EnvironmentCheck,
        Commands.WatchMode,
        Commands.SetInputBlock,
        Commands.Audit,
    };

    /// <summary>会产生可见结果的动作：状态层优先显示这一条，而不是"又在移动鼠标"。</summary>
    private static readonly HashSet<string> ActionCommands = new(StringComparer.Ordinal)
    {
        Commands.Start,
        Commands.Snapshot,
        Commands.Logoff,
        Commands.EnvironmentFix,
        Commands.AgentCapture,
        Commands.AgentClick,
        Commands.AgentDrag,
        Commands.AgentType,
        Commands.AgentKey,
        Commands.AgentClipboardSet,
        Commands.PushFile,
        Commands.AgentShell,
    };

    /// <summary>
    /// 只看不动的命令。外部 agent 干活时会穿插查状态、列窗口，这些不能把"谁在操作"改成它自己——
    /// 否则控制台顶部会一直在真名和工具名之间来回跳。
    /// </summary>
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
    {
        Commands.Status,
        Commands.AgentStatus,
        Commands.AgentWindows,
        Commands.AgentUia,
        Commands.Environment,
        Commands.EnvironmentPlan,
        Commands.EnvironmentCheck,
    };

    private readonly object _activityGate = new();
    private string? _lastCommand;
    private long _lastCommandAt;
    private string? _lastAction;
    private long _lastActionAt;

    /// <summary>最近一个"不是控制台"的调用方（外部 agent 工具名）与时间。控制台轮询不算。</summary>
    private string? _lastClient;
    private long _lastClientAt;

    public IpcServer(
        SessionController controller,
        AgentChannel agent,
        Action<string> log,
        Action shutdown,
        string shotDirectory)
    {
        _controller = controller;
        _agent = agent;
        _log = log;
        _shutdown = shutdown;
        _shotDirectory = shotDirectory;
        _audit = new AuditLog(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentDesk", "logs", "audit.jsonl"),
            log);
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();

        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        IpcEndpointStore.Save(new IpcEndpoint(port, _token));
        _log($"IPC 已监听 127.0.0.1:{port}，端点信息写入 {IpcEndpointStore.FilePath}");

        _loop = Task.Run(() => LoopAsync(_cts.Token));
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
            // 已停止。
        }

        IpcEndpointStore.Delete();
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is not null)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log("IPC 接受连接失败：" + ex.Message);
                continue;
            }

            _ = Task.Run(() => HandleAsync(client), token);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                // 0 = 不限时：画面进程会长期占用这条连接发鼠标事件，
                // 空闲时读超时会把连接踢掉，下一次移动就要重连（手感上就是"第一下丢帧"）。
                client.ReceiveTimeout = 0;
                client.NoDelay = true;
                var stream = client.GetStream();

                using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };

                // 一条连接上可以连续跑多条命令：高频输入不必每条都新建 TCP。
                while (true)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                    {
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        return;
                    }

                    string response;
                    var quiet = false;

                    // noReply：画面进程只关心"发出去"，回执会把发送端的接收缓冲塞满，白等一趟。
                    var noReply = false;
                    try
                    {
                        using var document = JsonDocument.Parse(line);
                        var token = document.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
                        noReply = document.RootElement.TryGetProperty("noReply", out var nr)
                                  && nr.ValueKind == JsonValueKind.True;
                        if (!IsTokenValid(token))
                        {
                            response = JsonSerializer.Serialize(new ResponseDto(false, "令牌无效"), JsonOptions);
                        }
                        else
                        {
                            var command = document.RootElement.GetProperty("command").GetString() ?? string.Empty;
                            var arguments = document.RootElement.TryGetProperty("arguments", out var args) ? args : default;
                            var caller = document.RootElement.TryGetProperty("client", out var cl) && cl.ValueKind == JsonValueKind.String
                                ? cl.GetString()
                                : null;
                            quiet = command is Commands.AgentMove or Commands.AgentWheel;
                            RecordClient(ReadOnlyCommands.Contains(command) ? null : caller);
                            response = Dispatch(command, arguments, caller);
                        }
                    }
                    catch (Exception ex)
                    {
                        // 这里必须留堆栈：吞掉异常会让"命令失败"看起来像是 Agent 侧返回的。
                        _log("IPC 处理失败：" + ex);
                        response = JsonSerializer.Serialize(
                            new ResponseDto(false, ex.GetType().Name + ": " + ex.Message),
                            JsonOptions);
                    }

                    // 移动/滚轮是每秒几十条的高频命令，不写日志，否则磁盘 IO 直接变成瓶颈。
                    if (!quiet && response.Contains("\"ok\":false", StringComparison.Ordinal))
                    {
                        _log("IPC 响应失败：" + response);
                    }

                    if (noReply)
                    {
                        continue;
                    }

                    try
                    {
                        await writer.WriteLineAsync(response).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log("IPC 会话异常：" + ex.Message);
        }
    }

    /// <summary>
    /// 记下"这一条是谁发的"。控制台自己每秒都在轮询，不能让它把外部 agent 的名字冲掉，
    /// 所以只有非控制台的调用方才落进来。
    /// </summary>
    private void RecordClient(string? caller)
    {
        if (string.IsNullOrWhiteSpace(caller) ||
            string.Equals(caller, IpcClient.ConsoleClient, StringComparison.Ordinal))
        {
            return;
        }

        lock (_activityGate)
        {
            _lastClient = caller;
            _lastClientAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }

    /// <summary>
    /// 记一条"最近动态"给画中画状态层用。只进内存、不落盘，所以 <c>agentMove</c> /
    /// <c>agentWheel</c> 也能算进来（日志里看不到它们，但状态层能显示"正在移动鼠标"）。
    /// </summary>
    private void RecordActivity(string command)
    {
        if (QueryCommands.Contains(command))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_activityGate)
        {
            _lastCommand = command;
            _lastCommandAt = now;
            if (ActionCommands.Contains(command))
            {
                _lastAction = command;
                _lastActionAt = now;
            }
        }
    }

    private bool IsTokenValid(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(_token))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(candidate),
            Encoding.UTF8.GetBytes(_token));
    }

    /// <summary>给 HTTP 口用的入口：命令集、鉴权后的动作、审计全都和 IPC 走同一条路。</summary>
    public string DispatchExternal(string command, JsonElement arguments, string? caller) =>
        Dispatch(command, arguments, caller);

    private string Dispatch(string command, JsonElement arguments, string? caller = null)    {
        // 高频输入命令不逐条落日志：一次落盘就是一次同步文件写，几十次/秒会直接拖慢手感。
        if (!DangerPolicy.IsNoise(command))
        {
            _log("IPC 命令：" + command);
        }

        RecordActivity(command);

        var started = System.Diagnostics.Stopwatch.StartNew();
        var response = Invoke(command, arguments, caller);
        started.Stop();

        // 审计只记会改状态的：查询和高频移动不写，否则日志一天就上百兆。
        if (!DangerPolicy.IsNoise(command) && !DangerPolicy.IsQuery(command))
        {
            var ok = true;
            string? message = null;
            try
            {
                using var parsed = JsonDocument.Parse(response);
                ok = !parsed.RootElement.TryGetProperty("ok", out var okValue)
                     || okValue.ValueKind != JsonValueKind.False;
                message = parsed.RootElement.TryGetProperty("message", out var messageValue)
                    ? messageValue.GetString()
                    : null;
            }
            catch (JsonException)
            {
                // 解析不了就按成功记，审计不该因为格式问题丢行。
            }

            _audit.Write(caller, command, arguments.ValueKind == JsonValueKind.Undefined ? null : arguments.GetRawText(),
                ok, message, started.ElapsedMilliseconds);
        }

        return response;
    }

    private string Invoke(string command, JsonElement arguments, string? caller)
    {
        // 观看模式和人工接管都是"人在操作"，agent 一律不许动手。
        var humanUntil = Volatile.Read(ref _ownerUntilTicks);
        var humanOwned = humanUntil > DateTime.UtcNow.Ticks;
        if ((_watchMode || humanOwned) && command is Commands.AgentMove or Commands.AgentClick or Commands.AgentDrag
                or Commands.AgentType or Commands.AgentKey or Commands.AgentClipboardSet)
        {
            if (command is not Commands.AgentMove)
            {
                _log("观看模式拒绝输入命令：" + command);
            }

            var message = humanOwned
                ? $"人工正在操作，输入被拒绝。还剩 {Math.Max(1, (humanUntil - DateTime.UtcNow.Ticks) / TimeSpan.TicksPerSecond)} 秒自动交回"
                  + (_ownerReason is null ? string.Empty : $"（原因：{_ownerReason}）")
                  + "。要立刻拿回控制权：agentdesk-cli takeover --release（MCP 工具：agentdesk_takeover release=true）。"
                : "观看模式已开启：输入命令被拒绝（这是只看不动的状态，防止误操作）。"
                  + "人工接管期间本来就是这样的；要交回给 agent 操作，先关掉观看模式：agentdesk-cli watch --off（MCP：agentdesk_watch enabled=false）。";
            return JsonSerializer.Serialize(new ResponseDto(false, message), JsonOptions);
        }

        // 危险动作：掀会话、写系统目录、跑脚本。要显式确认。
        var allowDangerous = arguments.ValueKind == JsonValueKind.Object
                             && arguments.TryGetProperty("allowDangerous", out var allow)
                             && allow.ValueKind == JsonValueKind.True;
        var risk = DangerPolicy.Refuse(command, arguments, allowDangerous);
        if (risk is not null)
        {
            _log("拒绝危险动作：" + command);
            return JsonSerializer.Serialize(new ResponseDto(false,
                risk + " 这是危险动作，确认要执行就加 --allow-dangerous（MCP / HTTP：allowDangerous=true）。两种方式都会记进审计日志。"), JsonOptions);
        }

        return ExecuteSerialized(command, arguments);
    }

    /// <summary>要按顺序执行的命令：一次点击是一对 down/up，两串动作交错就会点出怪东西。</summary>
    private static readonly HashSet<string> SerializedCommands = new(StringComparer.Ordinal)
    {
        Commands.AgentClick,
        Commands.AgentDrag,
        Commands.AgentType,
        Commands.AgentKey,
        Commands.AgentClipboardSet,
        Commands.PushFile,
        Commands.AgentShell,
    };

    private string ExecuteSerialized(string command, JsonElement arguments)
    {
        if (!SerializedCommands.Contains(command))
        {
            return Execute(command, arguments);
        }

        Interlocked.Increment(ref _queued);
        try
        {
            if (!_inputGate.Wait(TimeSpan.FromSeconds(15)))
            {
                var ahead = Math.Max(1, Volatile.Read(ref _queued) - 1);
                return JsonSerializer.Serialize(new ResponseDto(false,
                    $"前面还有 {ahead} 个操作在排队，等了 15 秒还没轮到（通常是有个点击/输入卡住了）。"
                    + "等一下重试；要是反复超时，用 agentdesk-cli status 看是不是有别的 agent 占着。"), JsonOptions);
            }

            try
            {
                return Execute(command, arguments);
            }
            finally
            {
                _inputGate.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _queued);
        }
    }

    private string Execute(string command, JsonElement arguments)
    {
        switch (command)
        {
            case Commands.Status:
                string? lastCommand;
                long lastCommandAt;
                string? lastAction;
                long lastActionAt;
                string? clientName;
                long clientAt;
                lock (_activityGate)
                {
                    lastCommand = _lastCommand;
                    lastCommandAt = _lastCommandAt;
                    lastAction = _lastAction;
                    lastActionAt = _lastActionAt;
                    clientName = _lastClient;
                    clientAt = _lastClientAt;
                }

                var ownerUntil = Volatile.Read(ref _ownerUntilTicks);
                var humanOwned = ownerUntil > DateTime.UtcNow.Ticks;
                var status = new StatusDto(
                    _controller.State.ToString(),
                    (int)_controller.ChildSessionId,
                    ChildSessionApi.IsEnabled(out var enabled) && enabled,
                    _controller.InputBlocked,
                    _watchMode,
                    _controller.LastError,
                    lastCommand,
                    lastCommandAt,
                    lastAction,
                    lastActionAt,
                    clientName,
                    clientAt,
                    Owner: humanOwned ? "human" : "agent",
                    OwnerUntilUnixMs: humanOwned
                        ? new DateTimeOffset(ownerUntil, TimeSpan.Zero).ToUnixTimeMilliseconds()
                        : 0,
                    OwnerReason: humanOwned ? _ownerReason : null,
                    QueuedCommands: Volatile.Read(ref _queued));
                return JsonSerializer.Serialize(status, JsonOptions);

            case Commands.WatchMode:
                var wantWatch = arguments.ValueKind == JsonValueKind.Object
                                && arguments.TryGetProperty("enabled", out var watch)
                                && watch.ValueKind == JsonValueKind.True;
                _watchMode = wantWatch;

                // 同时把子会话里的 RDP 输入窗口关掉，和 BGI 的观看模式语义保持一致：
                // 即使有人直接操作宿主窗口，输入也进不去子会话。
                _controller.SetInputBlocked(wantWatch);
                return JsonSerializer.Serialize(
                    new ResponseDto(true, wantWatch ? "观看模式已开启" : "观看模式已关闭"),
                    JsonOptions);

            case Commands.SetInputBlock:
                var blocked = arguments.ValueKind == JsonValueKind.Object
                              && arguments.TryGetProperty("blocked", out var value)
                              && value.ValueKind == JsonValueKind.True;
                var applied = _controller.SetInputBlocked(blocked);
                return JsonSerializer.Serialize(
                    new ResponseDto(applied, applied ? null : "输入状态未改变（会话未就绪或提权不足）"),
                    JsonOptions);

            case Commands.Takeover:
            {
                var released = arguments.ValueKind == JsonValueKind.Object
                               && arguments.TryGetProperty("released", out var releasedValue)
                               && releasedValue.ValueKind == JsonValueKind.True;
                if (released)
                {
                    Volatile.Write(ref _ownerUntilTicks, 0);
                    _ownerReason = null;
                    _log("控制权已交回 agent");
                    return JsonSerializer.Serialize(new ResponseDto(true, "已交回给 agent，输入命令恢复。"), JsonOptions);
                }

                var seconds = arguments.ValueKind == JsonValueKind.Object
                              && arguments.TryGetProperty("seconds", out var secondsValue)
                    ? Math.Clamp(secondsValue.GetInt32(), 5, 3600)
                    : 120;
                var reason = OptionalString(arguments, "reason");
                Volatile.Write(ref _ownerUntilTicks, DateTime.UtcNow.AddSeconds(seconds).Ticks);
                _ownerReason = reason;
                _log($"人工接管 {seconds} 秒" + (reason is null ? string.Empty : "：" + reason));
                return JsonSerializer.Serialize(new ResponseDto(true,
                    $"人工接管 {seconds} 秒" + (reason is null ? string.Empty : $"（{reason}）")
                    + "。这期间 agent 的点击/输入会被拒，到点自动交回；提前交回用 agentdesk-cli takeover --release（MCP：agentdesk_takeover release=true）。"),
                    JsonOptions);
            }

            case Commands.Audit:
            {
                var tail = arguments.ValueKind == JsonValueKind.Object
                           && arguments.TryGetProperty("tail", out var tailValue)
                    ? tailValue.GetInt32()
                    : 20;
                var lines = _audit.Tail(tail);
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    message = lines.Count == 0
                        ? $"审计日志还没有记录（{_audit.FilePath}）"
                        : $"最近 {lines.Count} 条（{_audit.FilePath}）",
                    data = new { path = _audit.FilePath, lines },
                }, JsonOptions);
            }

            case Commands.Snapshot:
                // Host 的 RDP 窗口已被移到屏幕外，只用来维持会话；真实画面一律取子会话里的 Agent 抓屏。
                if (_agent.Status().Connected)
                {
                    var snapshotPath = OptionalString(arguments, "path")
                                       ?? Path.Combine(_shotDirectory, $"snap-{DateTime.Now:HHmmssfff}.png");
                    return Forward(AgentCommands.Capture, new { path = snapshotPath });
                }

                var path = _controller.Snapshot(_shotDirectory);
                return JsonSerializer.Serialize(new ResponseDto(path is not null, path), JsonOptions);

            case Commands.Logoff:
                _controller.Logoff();
                return JsonSerializer.Serialize(new ResponseDto(true, "已注销"), JsonOptions);

            case Commands.Shutdown:
                _shutdown();
                return JsonSerializer.Serialize(new ResponseDto(true, "正在退出"), JsonOptions);

            case Commands.Start:
                // 这里不假装能重建：RDP 对同一子会话只允许一条连接，重建必须
                // 由控制台带着自己的画面控件走一遍，从 IPC 里偷偷开一条会把画面踢掉。
                if (_controller.State is SessionState.Running)
                {
                    return JsonSerializer.Serialize(new ResponseDto(true,
                        $"会话已经在跑（子会话 {_controller.ChildSessionId}），直接用就行，不用重建。"), JsonOptions);
                }

                return JsonSerializer.Serialize(new ResponseDto(false,
                    $"会话当前是 {_controller.State}，没法在这里重建。"
                    + "已注销的会话要重开后台服务：agentdesk-cli shutdown，然后在控制台点「启动并连接」"
                    + "（或「重新开一个分身」）。"), JsonOptions);

            case Commands.Environment:
                return JsonSerializer.Serialize(_probe.Collect((int)_controller.ChildSessionId), JsonOptions);

            case Commands.EnvironmentPlan:
                return JsonSerializer.Serialize(EnvironmentProbe.Plan, JsonOptions);

            case Commands.EnvironmentCheck:
                try
                {
                    var checkId = OptionalString(arguments, "id") ?? throw new ArgumentException("缺少 id。");
                    return JsonSerializer.Serialize(
                        _probe.Check(checkId, (int)_controller.ChildSessionId), JsonOptions);
                }
                catch (Exception exception)
                {
                    _log("环境检查失败：" + exception.Message);
                    return JsonSerializer.Serialize(new ResponseDto(false, exception.Message), JsonOptions);
                }

            case Commands.EnvironmentFix:
                try
                {
                    var fixId = OptionalString(arguments, "id") ?? throw new ArgumentException("缺少 id。");
                    return JsonSerializer.Serialize(new ResponseDto(true, _probe.Fix(fixId)), JsonOptions);
                }
                catch (Exception exception)
                {
                    _log("环境修复失败：" + exception.Message);
                    return JsonSerializer.Serialize(new ResponseDto(false, exception.Message), JsonOptions);
                }

            case Commands.AgentStatus:
                return JsonSerializer.Serialize(_agent.Status(), JsonOptions);

            case Commands.AgentCapture:
                // 预览是连续的，调用方会给固定路径反复覆盖；没给才按时间戳新建。
                var shotPath = OptionalString(arguments, "path")
                               ?? Path.Combine(_shotDirectory, $"agent-{DateTime.Now:HHmmssfff}.jpg");
                var maxWidth = Int(arguments, "maxWidth");
                return Forward(AgentCommands.Capture, new { path = shotPath, maxWidth });

            case Commands.AgentMove:
                return Forward(AgentCommands.Move, new
                {
                    x = Int(arguments, "x"),
                    y = Int(arguments, "y"),
                });

            case Commands.AgentClick:
                return Forward(AgentCommands.Click, new
                {
                    x = Int(arguments, "x"),
                    y = Int(arguments, "y"),
                    button = arguments.TryGetProperty("button", out var button) ? button.GetString() : "left",
                    clicks = Int(arguments, "clicks") is 0 ? 1 : Int(arguments, "clicks"),
                });

            case Commands.AgentDrag:
                return Forward(AgentCommands.Drag, new
                {
                    fromX = Int(arguments, "fromX"),
                    fromY = Int(arguments, "fromY"),
                    toX = Int(arguments, "toX"),
                    toY = Int(arguments, "toY"),
                    button = arguments.TryGetProperty("button", out var dragButton) ? dragButton.GetString() : "left",
                    steps = Int(arguments, "steps") is 0 ? 24 : Int(arguments, "steps"),
                });

            case Commands.AgentClipboardGet:
                return Forward(AgentCommands.ClipboardGet, null);

            case Commands.AgentClipboardSet:
                return Forward(AgentCommands.ClipboardSet, new
                {
                    text = arguments.TryGetProperty("text", out var clipText) ? clipText.GetString() : string.Empty,
                });

            case Commands.PushFile:
            {
                // 子会话和主会话共用同一个文件系统（同一台机器、同一个用户），
                // 所以"投放"就是复制到目标路径，不需要走网络搬字节。
                var from = OptionalString(arguments, "from");
                if (string.IsNullOrWhiteSpace(from) || !File.Exists(from))
                {
                    return JsonSerializer.Serialize(new ResponseDto(false, "源文件不存在：" + from), JsonOptions);
                }

                var to = OptionalString(arguments, "to");
                if (string.IsNullOrWhiteSpace(to))
                {
                    to = Path.Combine(Path.GetTempPath(), Path.GetFileName(from));
                }

                var directory = Path.GetDirectoryName(to);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.Copy(from, to, overwrite: true);
                return JsonSerializer.Serialize(
                    new ResponseDto(true, $"已投放 {new FileInfo(to).Length:N0} 字节 → {to}"), JsonOptions);
            }

            case Commands.AgentWheel:
                return Forward(AgentCommands.Wheel, new
                {
                    x = Int(arguments, "x"),
                    y = Int(arguments, "y"),
                    delta = Int(arguments, "delta"),
                });

            case Commands.AgentType:
                return Forward(AgentCommands.Type, new
                {
                    text = arguments.TryGetProperty("text", out var text) ? text.GetString() : string.Empty,
                });

            case Commands.AgentKey:
                return Forward(AgentCommands.Key, new
                {
                    keys = arguments.TryGetProperty("keys", out var keys) ? keys.GetString() : string.Empty,
                });

            case Commands.AgentWindows:
                return Forward(AgentCommands.Windows, null);

            case Commands.AgentUia:
                return Forward(AgentCommands.Uia, new
                {
                    depth = Int(arguments, "depth") is 0 ? 5 : Int(arguments, "depth"),
                    max = Int(arguments, "max") is 0 ? 200 : Int(arguments, "max"),
                    window = OptionalString(arguments, "window"),
                });

            case Commands.AgentShell:
                return Forward(AgentCommands.Shell, new
                {
                    path = arguments.TryGetProperty("path", out var image) ? image.GetString() : string.Empty,
                    arguments = arguments.TryGetProperty("arguments", out var extra) ? extra.GetString() : string.Empty,
                    wait = Int(arguments, "wait"),
                });

            default:
                return JsonSerializer.Serialize(new ResponseDto(false, "未知命令：" + command), JsonOptions);
        }
    }

    private string Forward(string agentCommand, object? arguments)
    {
        try
        {
            return _agent.Send(agentCommand, arguments);
        }
        catch (Exception ex)
        {
            _log($"转发 {agentCommand} 失败：{ex}");
            // 参数错、状态不对这类，消息本身就是给人看的说明，别在前面糊一个异常类名。
            var text = ex is ArgumentException or InvalidOperationException or TimeoutException
                ? ex.Message
                : ex.GetType().Name + ": " + ex.Message;
            return JsonSerializer.Serialize(new ResponseDto(false, text), JsonOptions);
        }
    }

    private static int Int(JsonElement arguments, string name)
    {
        return arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value)
            ? (int)Math.Round(value.GetDouble())
            : 0;
    }

    private static string? OptionalString(JsonElement arguments, string name)
    {
        return arguments.ValueKind == JsonValueKind.Object
               && arguments.TryGetProperty(name, out var value)
               && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
