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
internal sealed partial class IpcServer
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

    /// <summary>人工接管开始的时刻（UTC ticks）；0 表示当前没有进行中的接管。</summary>
    private long _ownerSinceTicks;

    /// <summary>人最后一次动手的时刻。报"操作了多久"用这个，别把干等的托管时间算进去。</summary>
    private long _ownerLastTouchTicks;

    /// <summary>
    /// 这一段落里人到底动过手没有。0 = 只是挂着座位（自动接管误触发、或者手动接管后一直没碰），
    /// 1 = 真动过。不能拿时间戳比：接管那一刻两个时间戳本来就是一前一后，差几微秒也算"动过"。
    /// </summary>
    private int _ownerTouched;

    /// <summary>
    /// 最近一次结束的接管。人要是在 agent 断开期间操作完就走，交还回执谁也送不到，
    /// 只能靠 status 把这件事带到它下一次调用上。
    /// </summary>
    private string? _lastTakeoverId;
    private long _lastTakeoverEndedAtUnixMs;
    private int _lastTakeoverSeconds;
    private bool _lastTakeoverAuto;
    private string? _lastTakeoverNote;

    /// <summary>座位租约到期时刻（UTC ticks），0 表示没租出去。</summary>
    private long _leaseUntilTicks;

    /// <summary>租约持有者（调用方名字，同名即同一席位）。</summary>
    private string? _leaseOwner;

    /// <summary>上一次 acquire / renew 用的 TTL，renew 不带参数时沿用它。</summary>
    private int _leaseTtlSeconds = 120;

    /// <summary>人工接管开始那一刻的窗口标题集合，用来算"人在这期间开了/关了哪些窗口"。</summary>
    private HashSet<string>? _ownerBeforeWindows;

    /// <summary>本次接管的编号（也是落盘文件名）；null 表示当前没有进行中的接管。</summary>
    private string? _takeoverId;

    /// <summary>这次接管是不是桌面端检测到人动手自动开的（不是有人敲 takeover）。</summary>
    private bool _ownerAuto;

    /// <summary>接管开始那一刻的 UIA 值快照（控件键 → 值），用来算"人改了什么"。</summary>
    private Dictionary<string, string>? _ownerBeforeUia;

    /// <summary>接管开始那一刻的截图路径，交还时再抓一张凑成一对。</summary>
    private string? _ownerBeforeShot;

    /// <summary>接管开始那一刻的前台窗口标题，交还时比一下焦点有没有挪地方。</summary>
    private string? _ownerBeforeForeground;

    /// <summary>每秒检查接管到期的定时器；到期收尾和手动 release 共用 FinishTakeover。</summary>
    private System.Threading.Timer? _ownerTimer;

    /// <summary>收尾互斥：定时器和手动 release 同时进来时只让一个走完，别落两份报告。</summary>
    private int _ownerFinishBusy;

    /// <summary>
    /// 接管期间的过程帧：每秒抓一张，跟上一帧比，画面没变就把这张删掉。
    /// 人敲键盘、切窗口那几个瞬间才是 agent 真正需要看见的，逐帧存会把几分钟攒成几个 G。
    /// </summary>
    private readonly List<TakeoverFrame> _frames = new();
    private readonly object _frameLock = new();
    private CancellationTokenSource? _frameCts;
    private Task? _frameTask;
    private long _frameBytes;

    private const int MaxFramesPerTakeover = 60;
    private const long MaxFrameBytesPerTakeover = 40L * 1024 * 1024;

    private sealed record TakeoverFrame(int Seq, int AtSeconds, string Path, long Bytes);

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
        // occupant 是控制台自己查"谁占着 RDP"的内部探针：不算 agent 干了什么。
        // 不排掉的话，控制台一启动顶栏就变成「AgentDesk Agent · 正在执行 occupant」。
        Commands.Occupant,
        // yieldSurface 同理：控制台要画面时的内部协调，不是 agent 的动作。
        Commands.YieldSurface,
        Commands.SessionState,
        Commands.AgentPs,
        Commands.AgentJobList,
        Commands.AgentJobOutput,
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
        Commands.PullFile,
        Commands.AgentShell,
        Commands.AgentKill,
        Commands.AgentUiaSet,
        Commands.AgentUiaClick,
        Commands.AgentWindow,
        Commands.AgentKeepAwake,
        Commands.AgentJobRun,
        Commands.AgentJobCancel,
        Commands.AgentDisplay,
    };

    private readonly object _activityGate = new();
    private string? _lastCommand;
    private long _lastCommandAt;
    private string? _lastAction;
    private long _lastActionAt;

    /// <summary>
    /// 最近一条被危险动作准入拦下的命令。留着是为了让控制台顶栏说实话：
    /// 只记 LastCommand 的话，一条被拒的 logoff 会让顶栏一直显示「正在注销会话」。
    /// </summary>
    private string? _lastRefusal;
    private long _lastRefusalAt;
    private string? _lastRefusalReason;

    /// <summary>
    /// agent 发过 <c>start</c>、但当时没有可用会话：控制台轮询看到这个时间戳就自己建会话。
    /// 会话起来后清零。
    /// </summary>
    private long _startRequestedAt;

    /// <summary>
    /// 控制台最后一次来问话的时间。控制台每秒轮询一次 <c>status</c>，
    /// 所以"几秒内没人问过"就等于控制台没开——<c>start</c> 靠它判断"这条请求有没有人接"。
    /// </summary>
    private long _consoleSeenAt;

    /// <summary>最近一个"不是控制台"的调用方（外部 agent 工具名）与时间。控制台轮询不算。</summary>
    private string? _lastClient;
    private long _lastClientAt;

    /// <summary>最近一次 Forward 到 Agent 的往返耗时（毫秒），-1 表示还没连上过。</summary>
    private int _lastAgentRttMs = -1;

    /// <summary>上次量 RTT 的时刻（TickCount64）。空闲时 status 会按这个间隔自己补探活。</summary>
    private long _agentRttAt;

    /// <summary>最近一条命令的执行耗时（毫秒）。status 用它给性能信号。</summary>
    private int _lastCommandMs;

    /// <summary>
    /// 看门狗：agent 静默但画面在动 → 说明有人（或别的程序）在动界面，把控制权交给人工。
    /// 默认关，开了才起定时器。
    /// </summary>
    private System.Threading.Timer? _watchdogTimer;
    private volatile bool _watchdogEnabled;
    private int _watchdogIdleSeconds = 180;
    private string? _watchdogNote;
    private int _watchdogBusy;
    // 刚交回过人：这段时间内不再重复判定，否则每 5 秒一次 tick 会反复交回、反复记审计。
    private long _watchdogHoldUntilTicks;

    // Agent 卡住后的自动恢复：0 空闲，1 进行中。只允许一个恢复任务，避免连环重启。
    private int _agentRecovering;
    private string? _agentRecoveryNote;

    // 重拉失败后的冷却：不然控制台每秒轮询一次 status，会每秒都去重启一遍。
    private long _agentRetryAfterTicks;

    // 截图/OCR 写盘计数：攒够一批再检查目录大小，不必每张都扫一遍。
    private int _shotWrites;

    /// <summary>后台常驻模式：会话没在跑时，收到命令先把它建出来再执行。</summary>
    private readonly bool _onDemandSession;
    private volatile bool _agentActive;

    /// <summary>这些命令只查状态、或本身就管会话生死，不需要先有会话。</summary>
    private static readonly HashSet<string> SessionFree = new(StringComparer.Ordinal)
    {
        Commands.Status,
        Commands.AgentStatus,
        Commands.Start,
        Commands.Logoff,
        Commands.Shutdown,
        Commands.Environment,
        Commands.EnvironmentPlan,
        Commands.EnvironmentCheck,
        Commands.EnvironmentFix,
        Commands.Occupant,
        Commands.KickOccupant,
        // 让画面只跟"现有连接"有关，不该为了它去建会话。
        Commands.YieldSurface,
        // 只是查一下会话状态，当然也不该先把会话建出来。
        Commands.SessionState,
        Commands.Audit,
        Commands.Lease,
        Commands.Takeover,
        Commands.WatchMode,
        Commands.SetInputBlock,
    };

    public IpcServer(
        SessionController controller,
        AgentChannel agent,
        Action<string> log,
        Action shutdown,
        string shotDirectory,
        bool onDemandSession = false)
    {
        _controller = controller;
        _agent = agent;
        _log = log;
        _shutdown = shutdown;
        _shotDirectory = shotDirectory;
        _onDemandSession = onDemandSession;
        controller.StateChanged += state =>
        {
            if (state is SessionState.LoggingOff or SessionState.LoggedOff or SessionState.Failed)
                _agentActive = false;
        };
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

        // 接管到期收尾。以前只有人显式 --release 才走收尾，自动接管"停手 25 秒自动交回"
        // 其实没人执行：画面放开了，但报告不落、过程帧不停、开始时刻不清，
        // 下一段接管接着上一段的 id 算时长，能报出 680 / 1456 秒。
        _ownerTimer = new System.Threading.Timer(_ => CheckOwnerExpiry(), null, 1000, 1000);
    }

    public void Stop()
    {
        _cts.Cancel();
        try
        {
            _ownerTimer?.Dispose();
            _ownerTimer = null;
        }
        catch (Exception)
        {
            // 已经停了。
        }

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
                            quiet = command is Commands.AgentMove or Commands.AgentWheel || IsPreview(command, caller);

                            // 只读命令（status / windows / ocr / capture…）也要记名字：
                            // 原来这里传 null，等于"agent 只看不点就永远显示 AgentDesk Agent"，
                            // 用户换成 DeepSeek 之后顶栏还挂着旧名字就是这么来的。控制台自己发的不记（RecordClient 里挡）。
                            RecordClient(caller);

                            // 控制台每秒都会来问一次 status：这里记个到访时间，
                            // 用来回答"现在到底有没有控制台在跑"（start 挂号要看这个）。
                            if (string.Equals(caller, IpcClient.ConsoleClient, StringComparison.Ordinal))
                            {
                                Volatile.Write(ref _consoleSeenAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                            }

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

    // start 立即返回；需要用到子会话的命令在 EnsureSessionFor 里等同一次启动完成。
    private async Task StartOnDemandAsync()
    {
        try
        {
            await _controller.StartAsync(connectFromHost: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log("按需建会话失败：" + ex.GetBaseException().Message);
        }
    }

    private string? EnsureSessionFor(string command)
    {
        if (!_onDemandSession || SessionFree.Contains(command))
        {
            return null;
        }

        var state = _controller.State;
        if (state == SessionState.Running)
        {
            return null;
        }

        if (state is SessionState.Idle or SessionState.LoggedOff or SessionState.Failed)
        {
            _log($"后台常驻：{command} 来了，当前 {state}，先把会话建出来");
            _ = StartOnDemandAsync();
        }

        var deadline = Environment.TickCount64 + 60_000;
        while (Environment.TickCount64 < deadline)
        {
            if (_controller.State == SessionState.Running)
            {
                _log($"按需建会话完成，{command} 继续下发");
                return null;
            }

            if (_controller.State is SessionState.LoggingOff or SessionState.LoggedOff)
            {
                return "分身正在注销，命令未执行。";
            }

            if (_controller.State == SessionState.Failed)
            {
                return "会话没起来：" + (_controller.LastError ?? "后台没给原因，看 host.log。");
            }

            Thread.Sleep(300);
        }

        return $"等了 60 秒会话还没起来（当前 {_controller.State}），这条命令没执行。再试一次，或者用 status 看卡在哪。";
    }

    private static bool IsPreview(string command, string? caller) =>
        caller == IpcClient.ConsoleClient && command is Commands.AgentCapture or Commands.Pointer;

    private string Dispatch(string command, JsonElement arguments, string? caller = null)
    {
        // 不带参数的动手指令（start / logoff / shutdown）传过来是 JSON null，
        // 不是 Undefined。不归一化的话，审计里一碰就抛
        // "requires an element of type 'Object'"，命令本身也连带失败。
        if (arguments.ValueKind == JsonValueKind.Null)
        {
            arguments = default;
        }

        // 画中画的抓帧和指示圈只跟随现有会话。注销时即使还有一帧在路上，也不能重新唤醒。
        var preview = IsPreview(command, caller);
        if (_controller.State == SessionState.LoggingOff && (!SessionFree.Contains(command) || command == Commands.Start))
        {
            return JsonSerializer.Serialize(new ResponseDto(false, "分身正在注销，请稍后再试。"), JsonOptions);
        }

        if (preview && _controller.State != SessionState.Running)
        {
            return JsonSerializer.Serialize(new ResponseDto(false, "正在等分身画面就绪。"), JsonOptions);
        }

        // 高频输入命令不逐条落日志：一次落盘就是一次同步文件写，几十次/秒会直接拖慢手感。
        if (!preview && !DangerPolicy.IsNoise(command))
        {
            _log("IPC 命令：" + command);
        }

        if (!preview)
        {
            RecordActivity(command);
        }

        // 后台常驻：命令要用子会话，但会话还没建——先建出来再执行（等的时候这条连接是独占的，不影响别的轮询）。
        if (!preview && EnsureSessionFor(command) is { } notReady)
        {
            return JsonSerializer.Serialize(new ResponseDto(false, notReady), JsonOptions);
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        var response = Invoke(command, arguments, caller);
        started.Stop();
        Volatile.Write(ref _lastCommandMs, (int)started.ElapsedMilliseconds);

        // 审计只记会改状态的：查询和高频移动不写，否则日志一天就上百兆。
        if (!preview && !DangerPolicy.IsNoise(command) && !DangerPolicy.IsQuery(command))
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

            _audit.Write(caller, command, SanitizedArguments(command, arguments),
                ok, message, started.ElapsedMilliseconds);
        }

        return response;
    }

    /// <summary>
    /// 审计里落什么参数。<c>type --secret</c> 的正文必须抹掉：密码、验证码、私钥
    /// 一旦写进 audit.jsonl 就永久留在磁盘上了，谁都能翻。
    /// </summary>
    private static string? SanitizedArguments(string command, JsonElement arguments)
    {
        if (arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        var secret = arguments.TryGetProperty("secret", out var secretArg) && secretArg.ValueKind == JsonValueKind.True;
        if (!secret || !arguments.TryGetProperty("text", out var textArg))
        {
            return arguments.GetRawText();
        }

        var length = textArg.ValueKind == JsonValueKind.String ? textArg.GetString()?.Length ?? 0 : 0;
        var copy = new Dictionary<string, object?>();
        foreach (var property in arguments.EnumerateObject())
        {
            copy[property.Name] = property.NameEquals("text")
                ? $"***（{length} 字符，未入日志）"
                : JsonSerializer.Deserialize<object>(property.Value.GetRawText());
        }

        return JsonSerializer.Serialize(copy);
    }

    /// <summary>
    /// 会不会真实动到座位（键鼠、启动、作业、改控件）。观看模式、人工接管、座位租约都按这一组判。
    /// 只读命令（截图、枚举窗口、看作业输出、读剪贴板）不在此列，永远放行。
    /// </summary>
    private static bool IsInputCommand(string command) => command is
        Commands.AgentMove or Commands.AgentClick or Commands.AgentDrag
        or Commands.AgentType or Commands.AgentKey or Commands.AgentClipboardSet
        or Commands.AgentUiaClick or Commands.AgentUiaSet or Commands.AgentWindow
        or Commands.AgentWheel or Commands.AgentShell
        or Commands.AgentJobRun or Commands.AgentJobCancel;

    private string Invoke(string command, JsonElement arguments, string? caller)
    {
        // 只有人工接管期间才拦 agent。观看模式（_watchMode）只管挡本机键鼠——
        // 那是控制台禁用 RDP 控件做到的，不该顺手把 agent 也冻住：
        // 「人看着就让 AI 停手」是"接管"该管的事，不是"观看"。
        var humanUntil = Volatile.Read(ref _ownerUntilTicks);
        var humanOwned = humanUntil > DateTime.UtcNow.Ticks;
        var agentLogoff = command == Commands.Logoff && caller != IpcClient.ConsoleClient;
        if (agentLogoff && humanOwned)
        {
            return JsonSerializer.Serialize(new ResponseDto(false, "人正在接管分身，请等交回后再注销。"), JsonOptions);
        }

        if (humanOwned && IsInputCommand(command))
        {
            if (command is not Commands.AgentMove)
            {
                _log("人工接管拒绝输入命令：" + command);
            }

            var message = $"人工正在操作，输入被拒绝。还剩 {Math.Max(1, (humanUntil - DateTime.UtcNow.Ticks) / TimeSpan.TicksPerSecond)} 秒自动交回"
                  + (_ownerReason is null ? string.Empty : $"（原因：{_ownerReason}）")
                  + "。**先别继续发输入命令**：用 agentdesk-screenshot 或 agentdesk-cli windows 看一眼人在改什么，等他交回；"
                  + "确认人已经走开再拿回控制权：agentdesk-cli takeover --release（MCP 工具：agentdesk_takeover release=true）。"
                  + "人在操作期间交还回执会给出他改了什么、动了多久。";
            return JsonSerializer.Serialize(new ResponseDto(false, message), JsonOptions);
        }

        // 座位租约：多个 agent 抢同一个子会话时，只有持有者能动，其余直接回 seat_busy。
        // 没租约时（常见情况：只接了一个 agent）整段跳过，行为与以前一致。
        var leaseUntil = Volatile.Read(ref _leaseUntilTicks);
        if (leaseUntil > DateTime.UtcNow.Ticks
            && Volatile.Read(ref _leaseOwner) is { Length: > 0 } leaseOwner
            && !string.Equals(caller, leaseOwner, StringComparison.OrdinalIgnoreCase)
            && (IsInputCommand(command) || agentLogoff)
            && command is not Commands.Lease)
        {
            var left = Math.Max(1, (leaseUntil - DateTime.UtcNow.Ticks) / TimeSpan.TicksPerSecond);
            _log($"seat_busy：{caller ?? "匿名"} 想在 {leaseOwner} 持租时动手（{command}）");
            return JsonSerializer.Serialize(new ResponseDto(false,
                $"座位被「{leaseOwner}」占用，还剩 {left} 秒（seat_busy）。等它释放，或者用它自己的名字调用；"
                + "抢之前先 agentdesk-cli lease --status 看谁在占。"), JsonOptions);
        }

        // 危险动作：掀会话、写系统目录、跑脚本。要显式确认。
        var allowDangerous = arguments.ValueKind == JsonValueKind.Object
                             && arguments.TryGetProperty("allowDangerous", out var allow)
                             && allow.ValueKind == JsonValueKind.True;
        var risk = DangerPolicy.Refuse(command, arguments, allowDangerous);
        if (risk is not null)
        {
            _log("拒绝危险动作：" + command);
            lock (_activityGate)
            {
                _lastRefusal = command;
                _lastRefusalAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _lastRefusalReason = risk;
            }

            return JsonSerializer.Serialize(new ResponseDto(false,
                risk + " 这是危险动作，确认要执行就加 --allow-dangerous（MCP / HTTP：allowDangerous=true）。两种方式都会记进审计日志。"), JsonOptions);
        }

        // 只有实际使用分身才触发预览。控制台的轮询、抓帧和手动启动不算 AI 操作。
        if (caller != IpcClient.ConsoleClient && (command == Commands.Start || !SessionFree.Contains(command)))
        {
            if (!_agentActive && _onDemandSession)
            {
                _ = Task.Run(() =>
                {
                    try { HostWake.RestoreBackgroundConsole(); }
                    catch (Exception ex) { _log("恢复托盘失败：" + ex.Message); }
                });
            }
            _agentActive = true;
        }
        return ExecuteSerialized(command, arguments, caller);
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
        Commands.PullFile,
        Commands.AgentShell,
        Commands.AgentKill,
        Commands.AgentUiaSet,
        Commands.AgentUiaClick,
        Commands.AgentWindow,
    };

    private string ExecuteSerialized(string command, JsonElement arguments, string? caller = null)
    {
        if (!SerializedCommands.Contains(command))
        {
            return Execute(command, arguments, caller);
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
                return Execute(command, arguments, caller);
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

    /// <summary>
    /// 看门狗：agent 静默但画面在被改，说明有人在动界面。每隔几秒比一次画面指纹，
    /// 连续两次不一样就认为"有人在操作"，把控制权交回人 120 秒并记一条审计。
    /// <para>
    /// 关的时候完全不起定时器，不占 CPU、不抓帧。
    /// </para>
    /// </summary>
    private void ApplyWatchdog(bool enabled, int idleSeconds)
    {
        _watchdogIdleSeconds = Math.Clamp(idleSeconds, 15, 3600);
        _watchdogEnabled = enabled;

        _watchdogTimer?.Dispose();
        _watchdogTimer = null;

        if (!enabled)
        {
            _watchdogNote = null;
            Volatile.Write(ref _watchdogHoldUntilTicks, 0);
            _log("看门狗已关");
            return;
        }

        _watchdogNote = null;
        Volatile.Write(ref _watchdogHoldUntilTicks, 0);
        _log($"看门狗已开：静默 {_watchdogIdleSeconds} 秒后开始比对画面");
        _watchdogTimer = new System.Threading.Timer(_ => WatchdogTick(), null,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private void WatchdogTick()
    {
        if (!_watchdogEnabled || Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
        {
            return;
        }

        try
        {
            // 刚交回过人，人正在操作，画面当然在动。冷却期内不再判定，
            // 否则 5 秒一个 tick 会把接管时间无限续下去，审计也被刷满。
            if (Volatile.Read(ref _watchdogHoldUntilTicks) > DateTime.UtcNow.Ticks)
            {
                return;
            }

            // 最近有命令在跑，说明 agent 还在干活，不用管。
            long lastCommandAt;
            lock (_activityGate)
            {
                lastCommandAt = _lastCommandAt;
            }

            var idleMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lastCommandAt;
            if (idleMs < _watchdogIdleSeconds * 1000L)
            {
                return;
            }

            if (!_agent.Status().Connected)
            {
                return;
            }

            var shot = Path.Combine(_shotDirectory, "watchdog.jpg");
            // 抓帧只等 1.5 秒：看门狗是背景任务，不能为了比两帧把命令通道占住 8 秒。
            try
            {
                _ = _agent.Send(AgentCommands.Capture, new { path = shot, maxWidth = 480 }, 1500);
            }
            catch (Exception)
            {
                return;
            }

            var firstHash = File.Exists(shot) ? Hash(shot) : null;
            Thread.Sleep(1200);

            try
            {
                _ = _agent.Send(AgentCommands.Capture, new { path = shot, maxWidth = 480 }, 1500);
            }
            catch (Exception)
            {
                return;
            }

            var secondHash = File.Exists(shot) ? Hash(shot) : null;
            if (firstHash is null || secondHash is null || firstHash == secondHash)
            {
                return;
            }

            // 画面在自己动，而 agent 没在下命令：交回给站在屏幕前的人。
            Volatile.Write(ref _ownerUntilTicks, DateTime.UtcNow.AddSeconds(120).Ticks);
            Volatile.Write(ref _watchdogHoldUntilTicks, DateTime.UtcNow.AddSeconds(120).Ticks);
            _ownerReason = "看门狗：agent 静默但画面在变";
            var raised = BringConsoleToFront();
            _watchdogNote = $"刚触发（{DateTime.Now:HH:mm:ss}）：agent 静默 {idleMs / 1000} 秒，画面仍在变，已交回人 120 秒"
                            + (raised ? "，已把控制台叫到前台" : "，但没能把控制台叫到前台（可能被别的窗口占着焦点）");
            _log(_watchdogNote);
            _audit.Write("看门狗", Commands.Watchdog, "{\"reason\":\"agent 静默但画面在变\"}", true, _watchdogNote, 0);
        }
        catch (Exception ex)
        {
            _log("看门狗检查失败：" + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogBusy, 0);
        }
    }

    private static string? Hash(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ------------------------------------------------------------ 把控制台叫到前台

    private const int SwShow = 5;
    private const int SwRestore = 9;

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder text, int maxCount);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    /// <summary>
    /// 控制台窗口是 WPF 的 <c>HwndWrapper[…]</c>、标题固定叫 AgentDesk。
    /// 不能用 Process.MainWindowHandle：窗口收进托盘后它是 0。
    /// </summary>
    private static bool BringConsoleToFront()
    {
        try
        {
            var found = IntPtr.Zero;
            EnumWindows((window, _) =>
            {
                var className = new StringBuilder(256);
                GetClassName(window, className, className.Capacity);
                if (!className.ToString().StartsWith("HwndWrapper", StringComparison.Ordinal))
                {
                    return true;
                }

                var title = new StringBuilder(256);
                GetWindowText(window, title, title.Capacity);
                if (title.ToString() != "AgentDesk")
                {
                    return true;
                }

                found = window;
                return false;
            }, IntPtr.Zero);

            if (found == IntPtr.Zero)
            {
                return false;
            }

            if (IsIconic(found))
            {
                ShowWindow(found, SwRestore);
            }

            ShowWindow(found, SwShow);
            return SetForegroundWindow(found);
        }
        catch (Exception)
        {
            return false;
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

