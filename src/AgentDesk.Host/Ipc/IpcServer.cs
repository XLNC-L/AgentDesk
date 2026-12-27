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

    /// <summary>
    /// 一段接管结束：算时长、比窗口与控件、抓尾帧、落报告、清状态，返回给调用方的回执。
    /// 手动 --release 和"停手到期自动收尾"必须走同一段代码——分两处写就会一处修了另一处忘。
    /// 没有进行中的接管时返回一句说明，不报错。
    /// </summary>
    private (string Receipt, string Id) FinishTakeover()
    {
        var since0 = Volatile.Read(ref _ownerSinceTicks);
        if (since0 == 0)
        {
            return ("现在没有进行中的接管，输入本来就是 agent 的。", string.Empty);
        }

        var since = Volatile.Read(ref _ownerSinceTicks);
        var endedAt = DateTime.UtcNow;

        // 座位交回 agent：把接管期间收起来的指示圈放开。
        MutePointer(false);

        // "你操作了多久"要从人最后一次动手算，不能从接管开始算：
        // 人滑两下就走开，座位还挂着等到期，按开始算会报成几百秒，谁看都觉得不对。
        // 一次都没动过手（lastTouch 还是接管那一刻的初值）就报 0 秒，
        // 不能凑个 1 秒——"操作了 1 秒"和"压根没动手"在交接记录里是两回事。
        var lastTouch = Volatile.Read(ref _ownerLastTouchTicks);
        var touched = Volatile.Read(ref _ownerTouched) != 0
                      && lastTouch > since
                      && lastTouch <= endedAt.Ticks;
        var heldFor = since > 0 && touched
            ? (int)Math.Max(1, (lastTouch - since) / TimeSpan.TicksPerSecond)
            : 0;
        var id = _takeoverId ?? DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var wasAuto = _ownerAuto;
        var holdReason = _ownerReason;

        // 1) 窗口增删：交接前后比标题集合。
        var beforeWindows = _ownerBeforeWindows;
        _ownerBeforeWindows = null;
        var opened = new List<string>();
        var closed = new List<string>();
        var windowNote = string.Empty;
        if (beforeWindows is not null)
        {
            var afterWindows = SnapshotWindowTitles();
            opened = afterWindows.Except(beforeWindows).Take(6).ToList();
            closed = beforeWindows.Except(afterWindows).Take(6).ToList();
            var parts = new List<string>();
            if (opened.Count > 0)
            {
                parts.Add($"新开 {opened.Count} 个窗口（{string.Join("、", opened)}）");
            }

            if (closed.Count > 0)
            {
                parts.Add($"关掉 {closed.Count} 个（{string.Join("、", closed)}）");
            }

            windowNote = parts.Count == 0
                ? "窗口没有增删，可能只是改内容、填表单、勾选项。"
                : string.Join("；", parts) + "。";

            // 焦点变化单独说一句：窗口都没增删、但人换了窗口继续弄，是接管里最常见的情况。
            var beforeFocus = _ownerBeforeForeground;
            var afterFocus = SnapshotForegroundTitle();
            if (!string.IsNullOrWhiteSpace(beforeFocus)
                && !string.IsNullOrWhiteSpace(afterFocus)
                && !string.Equals(beforeFocus, afterFocus, StringComparison.Ordinal))
            {
                windowNote += $"焦点从「{Shorten(beforeFocus)}」挪到了「{Shorten(afterFocus)}」。";
            }
        }

        _ownerBeforeForeground = null;

        // 2) 控件值改动：接管前后各抓一次 UIA 值，只报变了的那几项。
        var beforeUia = _ownerBeforeUia;
        _ownerBeforeUia = null;
        var uiaChanges = new List<string>();
        var uiaNote = string.Empty;
        if (beforeUia is not null)
        {
            var afterUia = SnapshotUiaValues();
            foreach (var pair in afterUia)
            {
                if (beforeUia.TryGetValue(pair.Key, out var oldValue)
                    && !string.Equals(oldValue, pair.Value, StringComparison.Ordinal))
                {
                    var parts = pair.Key.Split('|');
                    var label = parts.Length >= 3 && parts[2].Length > 0
                        ? parts[2]
                        : parts.Length >= 2 && parts[1].Length > 0
                            ? parts[1]
                            : parts[0];
                    uiaChanges.Add($"{label}：「{Shorten(oldValue)}」→「{Shorten(pair.Value)}」");
                }
            }

            var appeared = afterUia.Keys.Except(beforeUia.Keys).Count();
            var vanished = beforeUia.Keys.Except(afterUia.Keys).Count();
            var bits = new List<string>();
            if (uiaChanges.Count > 0)
            {
                bits.Add($"{uiaChanges.Count} 处值改动（{string.Join("；", uiaChanges.Take(6))}）");
            }

            if (appeared > 0)
            {
                bits.Add($"出现 {appeared} 个新控件");
            }

            if (vanished > 0)
            {
                bits.Add($"消失 {vanished} 个");
            }

            uiaNote = bits.Count == 0 ? "控件值也没变。" : string.Join("；", bits) + "。";
        }

        // 3) 对照帧：接管开始那张 + 现在这张。
        var beforeShot = _ownerBeforeShot;
        _ownerBeforeShot = null;
        var frames = StopFrameSampling();
        var afterShot = SnapshotShot("takeover-after-" + id);

        // 4) 落盘，供事后 agentdesk-cli takeover report --id 查。
        var summary = string.Join(" ", new[] { windowNote, uiaNote }.Where(s => s.Length > 0));
        SaveTakeoverReport(new
        {
            id,
            startedAt = since > 0 ? new DateTime(since, DateTimeKind.Utc).ToString("o") : null,
            endedAt = endedAt.ToString("o"),
            heldSeconds = heldFor,
            auto = wasAuto,
            reason = holdReason,
            openedWindows = opened,
            closedWindows = closed,
            uiaChanges,
            beforeShot,
            afterShot,
            frames = frames.Select(f => new
            {
                seq = f.Seq,
                atSeconds = f.AtSeconds,
                path = f.Path,
            }).ToList(),
            frameCount = frames.Count,
            summary,
        });

        // 5) 留着给下一条 status：人在操作完就走开的情况下，agent 只能靠这里
        //    知道自己错过了什么——交还那一刻没有任何东西推得到它。
        Volatile.Write(ref _lastTakeoverEndedAtUnixMs, endedAt.ToUniversalTime()
            .Subtract(DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMillisecond);
        _lastTakeoverId = id;
        _lastTakeoverSeconds = heldFor;
        _lastTakeoverAuto = wasAuto;
        _lastTakeoverNote = summary.Length > 300 ? summary[..300] + "…" : summary;

        Volatile.Write(ref _ownerUntilTicks, 0);
        Volatile.Write(ref _ownerSinceTicks, 0);
        Volatile.Write(ref _ownerLastTouchTicks, 0);
        Volatile.Write(ref _ownerTouched, 0);
        _ownerReason = null;
        _takeoverId = null;
        _ownerAuto = false;
        _log($"控制权已交回 agent（{id}）" + (heldFor > 0 ? $"，人工共操作 {heldFor} 秒" : "，人没动手"));

        var receipt = new StringBuilder();
        receipt.Append("已交回给 agent，输入命令恢复。")
            .Append(heldFor > 0 ? $"人工这次一共操作了 {heldFor} 秒" : "这次人没动手，座位只是挂着（自动接管误触发或人还没碰）")
            .Append(wasAuto ? "（桌面端检测到人动手，自动开的接管）。" : "。")
            .Append(windowNote)
            .Append(uiaNote);
        if (beforeShot is not null || afterShot is not null)
        {
            receipt.Append("对照截图：").Append(beforeShot ?? "（没抓到）").Append(" → ").Append(afterShot ?? "（没抓到）").Append('。');
        }

        if (frames.Count > 0)
        {
            var marks = string.Join("、", frames.Take(8).Select(f => f.AtSeconds + " 秒"));
            receipt.Append($"过程帧 {frames.Count} 张（")
                .Append(frames.Count > 8 ? marks + " 等" : marks)
                .Append("），要看细节直接打开 ")
                .Append(Path.Combine(_shotDirectory, "takeover"))
                .Append('。');
        }
        else
        {
            receipt.Append("这期间画面没变，没留过程帧。");
        }

        receipt.Append($"完整记录：agentdesk-cli takeover report --id {id}（MCP：agentdesk_takeover {{action:\"report\",id:\"{id}\"}}）。")
            .Append("接手前先用 agentdesk-cli windows 或 agentdesk-screenshot 看一眼现在的状态，别按交接前的旧画面继续点。");

        return (receipt.ToString(), id);
    }
    /// 每秒看一眼接管有没有到期。到期就按"人停手"收尾：落报告、写 lastTakeover、
    /// 停过程帧、清开始时刻——和手动 --release 走同一个 FinishTakeover。
    /// </summary>
    private void CheckOwnerExpiry()
    {
        try
        {
            if (Volatile.Read(ref _ownerSinceTicks) == 0)
            {
                return;
            }

            // until 还是 0 = 这一段刚开、到期时间还没写进去（开段时要先拍快照，几百毫秒）。
            // 这种时候必须当"还没到期"，否则定时器一撞上就把刚开的接管当场收掉。
            var until = Volatile.Read(ref _ownerUntilTicks);
            if (until == 0 || until > DateTime.UtcNow.Ticks)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _ownerFinishBusy, 1, 0) != 0)
            {
                return;
            }

            try
            {
                // 拿锁后再确认一次：这中间人可能又动了一下把到期时间推后了。
                var untilNow = Volatile.Read(ref _ownerUntilTicks);
                if (Volatile.Read(ref _ownerSinceTicks) == 0
                    || untilNow == 0
                    || untilNow > DateTime.UtcNow.Ticks)
                {
                    return;
                }

                var (receipt, id) = FinishTakeover();
                if (id.Length > 0)
                {
                    _log($"接管到期（停手够时长），已自动交回 agent（{id}）");
                    _ = receipt;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _ownerFinishBusy, 0);
            }
        }
        catch (Exception ex)
        {
            _log("接管到期收尾失败：" + ex.Message);
        }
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

    /// <summary>
    /// 抓一次子会话顶层窗口标题（排掉空白），用于交接前后对比。
    /// 拿不到就返回空集合：窗口枚举失败不该让接管本身失败。
    /// </summary>
    private HashSet<string> SnapshotWindowTitles()
    {
        var titles = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var raw = Forward(AgentCommands.Windows, null);
            foreach (System.Text.RegularExpressions.Match match in
                     System.Text.RegularExpressions.Regex.Matches(raw, "\"title\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\""))
            {
                var text = System.Text.RegularExpressions.Regex.Unescape(match.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    titles.Add(text);
                }
            }
        }
        catch
        {
            // 枚举不到就算了，别把一次交接拖成错误
        }

        return titles;
    }

    /// <summary>
    /// 抓当前前台窗口标题（windows 回执里 foreground=true 那条）。
    /// 拿不到返回 null：焦点读不出来不该影响接管，最多报告里少一句。
    /// </summary>
    private string? SnapshotForegroundTitle()
    {
        try
        {
            using var document = JsonDocument.Parse(Forward(AgentCommands.Windows, null));
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data))
            {
                root = data;
            }

            if (root.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var window in root.EnumerateArray())
            {
                if (window.TryGetProperty("foreground", out var fg)
                    && fg.ValueKind == JsonValueKind.True
                    && window.TryGetProperty("title", out var title))
                {
                    var text = title.GetString();
                    return string.IsNullOrWhiteSpace(text) ? null : text;
                }
            }
        }
        catch
        {
            // 读不到就算了
        }

        return null;
    }

    /// <summary>接管报告落盘的位置：%LOCALAPPDATA%\AgentDesk\takeover。</summary>
    private static string TakeoverDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "takeover");

    /// <summary>
    /// 抓一份 UIA 值快照：控件键（类型/id/名字/位置）→ 值。
    /// <para>
    /// 只收"有值或有开关状态"的控件，别的对 diff 没意义。深度 3、上限 300：
    /// 再深就会在接管的那一刻卡住好几秒，人手已经放在鼠标上了。
    /// </para>
    /// </summary>
    private Dictionary<string, string> SnapshotUiaValues()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var raw = Forward(AgentCommands.Uia, new { depth = 3, max = 300, values = true });
            using var document = JsonDocument.Parse(raw);
            if (!document.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("nodes", out var nodes)
                || nodes.ValueKind != JsonValueKind.Array)
            {
                return values;
            }

            foreach (var node in nodes.EnumerateArray())
            {
                var value = node.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString()
                    : null;
                var toggle = node.TryGetProperty("toggle", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;
                if (string.IsNullOrEmpty(value) && string.IsNullOrEmpty(toggle))
                {
                    continue;
                }

                var name = node.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var type = node.TryGetProperty("type", out var ty) ? ty.GetString() ?? string.Empty : string.Empty;
                var id = node.TryGetProperty("id", out var i) ? i.GetString() ?? string.Empty : string.Empty;
                var x = node.TryGetProperty("x", out var px) ? px.GetInt32() : 0;
                var y = node.TryGetProperty("y", out var py) ? py.GetInt32() : 0;

                var key = $"{type}|{id}|{name}|{x},{y}";
                values[key] = string.IsNullOrEmpty(value) ? "toggle=" + toggle : value;
            }
        }
        catch (Exception ex)
        {
            _log("抓 UIA 值快照失败（不影响接管）：" + ex.Message);
        }

        return values;
    }

    /// <summary>抓一张图当接管前后的对照帧；抓不到就返回 null，不挡交接。</summary>
    private string? SnapshotShot(string name)
    {
        try
        {
            var path = Path.Combine(_shotDirectory, name + ".jpg");
            var raw = Forward(AgentCommands.Capture, new { path });
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                return null;
            }

            return File.Exists(path) ? path : null;
        }
        catch (Exception ex)
        {
            _log("抓接管对照帧失败（不影响接管）：" + ex.Message);
            return null;
        }
    }

    /// <summary>开始记过程帧。新一段接管才开始，续期不动它。</summary>
    private void StartFrameSampling(string id)
    {
        StopFrameSampling();
        lock (_frameLock)
        {
            _frames.Clear();
            _frameBytes = 0;
        }

        var folder = Path.Combine(_shotDirectory, "takeover");
        try
        {
            Directory.CreateDirectory(folder);
            var old = new DirectoryInfo(folder).GetFiles("*.jpg")
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            for (var i = 600; i < old.Count; i++)
            {
                try { old[i].Delete(); } catch { }
            }
        }
        catch (Exception ex)
        {
            _log("过程帧目录准备失败（不影响接管）：" + ex.Message);
        }

        var cts = new CancellationTokenSource();
        _frameCts = cts;
        _frameTask = Task.Run(() => SampleFramesAsync(id, cts.Token));
        _log("过程帧采样开始（" + id + "，一秒一张，画面没变就不存）");
    }

    private async Task SampleFramesAsync(string id, CancellationToken token)
    {
        var startedAt = DateTime.UtcNow;
        var lastSavedAt = startedAt;
        byte[]? previous = null;
        var seq = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var elapsed = (int)(DateTime.UtcNow - startedAt).TotalSeconds;
            var name = Path.Combine("takeover", $"frame-{id}-{seq:D3}");
            var (path, finger) = CaptureFrame(name);
            if (path is null || finger is null)
            {
                continue;
            }

            // 跟"上一张留下的"比：慢慢变化的东西（窗口一点点拖开）单帧差都不大，
            // 攒到看得出来了才该留一张。任务栏时钟已经不在指纹里，静止不会刷帧。
            if (previous is not null)
            {
                var diff = Fingerprint.Compare(previous, finger);
                var same = diff.Ratio <= Fingerprint.ChangeRatio && diff.Mean <= Fingerprint.MeanDelta;
                var faint = diff.Mean <= Fingerprint.MeanDelta * 3
                            && DateTime.UtcNow - lastSavedAt < TimeSpan.FromSeconds(2);
                if (same || faint)
                {
                    try { File.Delete(path); } catch { }
                    continue;
                }
            }

            previous = finger;
            lastSavedAt = DateTime.UtcNow;
            lock (_frameLock)
            {
                _frames.Add(new TakeoverFrame(seq, elapsed, path, new FileInfo(path).Length));
                _frameBytes += _frames[^1].Bytes;
                if (_frames.Count >= MaxFramesPerTakeover || _frameBytes >= MaxFrameBytesPerTakeover)
                {
                    _log($"过程帧到上限（{_frames.Count} 张 / {_frameBytes / 1024 / 1024} MB），这轮不再采样");
                    break;
                }
            }

            seq++;
        }
    }

    /// <summary>抓一帧，同时带回来画面指纹（64×36 灰度）。</summary>
    private (string? Path, byte[]? Finger) CaptureFrame(string name)
    {
        try
        {
            var path = Path.Combine(_shotDirectory, name + ".jpg");
            var raw = Forward(AgentCommands.Capture, new { path, fingerprint = true });
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                return (null, null);
            }

            byte[]? finger = null;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("fingerprint", out var fingerValue)
                && fingerValue.ValueKind == JsonValueKind.String
                && fingerValue.GetString() is { Length: > 0 } base64)
            {
                try { finger = Convert.FromBase64String(base64); } catch { }
            }

            return (File.Exists(path) ? path : null, finger);
        }
        catch (Exception ex)
        {
            _log("抓过程帧失败（不影响接管）：" + ex.Message);
            return (null, null);
        }
    }

    /// <summary>收工：停采样，把这一轮留下的帧交出去。</summary>
    private List<TakeoverFrame> StopFrameSampling()
    {
        var cts = _frameCts;
        _frameCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { _frameTask?.Wait(TimeSpan.FromSeconds(4)); } catch { }
            cts.Dispose();
        }

        _frameTask = null;
        lock (_frameLock)
        {
            return _frames.ToList();
        }
    }

    /// <summary>把一次接管写成 JSON，留在 takeover 目录里给 agent 事后查。</summary>
    private void SaveTakeoverReport(object report)
    {
        try
        {
            Directory.CreateDirectory(TakeoverDirectory);
            var name = (_takeoverId is { Length: > 0 } id ? id : DateTime.Now.ToString("yyyyMMdd-HHmmss")) + ".json";
            var path = Path.Combine(TakeoverDirectory, name);
            File.WriteAllText(path, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));
            PruneTakeoverReports();
        }
        catch (Exception ex)
        {
            _log("接管报告写盘失败：" + ex.Message);
        }
    }

    /// <summary>报告只留最近 60 份：一天接手几次，一年也就一千来个小文件。</summary>
    private void PruneTakeoverReports()
    {
        try
        {
            var files = new DirectoryInfo(TakeoverDirectory).GetFiles("*.json");
            if (files.Length <= 60)
            {
                return;
            }

            foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc).Skip(60))
            {
                file.Delete();
            }
        }
        catch (Exception)
        {
            // 清理失败不影响写报告。
        }
    }

    /// <summary>
    /// 报告这类"给人看的长文本"用它序列化：中文不转成 \uXXXX、缩进排好，
    /// 免得 agent 拿到的是一坨转义字符还得自己解。
    /// </summary>
    private static readonly JsonSerializerOptions ReadableJsonOptions = new(JsonOptions)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    /// <summary>
    /// 读接管历史：不带 id 列最近若干次，带 id 返回那一份的完整内容。
    /// </summary>
    private string ReadTakeoverReports(string? id, int limit)
    {
        try
        {
            var directory = new DirectoryInfo(TakeoverDirectory);
            if (!directory.Exists)
            {
                return JsonSerializer.Serialize(new ResponseDto(true,
                    "还没有接管记录。人工接手一次之后，这里会留下时长、窗口增删、控件改动和两张截图。"), JsonOptions);
            }

            if (!string.IsNullOrWhiteSpace(id))
            {
                var safe = Path.GetFileName(id.Trim());
                var path = Path.Combine(TakeoverDirectory, safe.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? safe : safe + ".json");
                if (!File.Exists(path))
                {
                    return JsonSerializer.Serialize(new ResponseDto(false,
                        $"没有编号为 {id} 的接管记录。用 agentdesk-cli takeover report 看有哪些。"), JsonOptions);
                }

                var raw = File.ReadAllText(path);
                try
                {
                    // 缩进 + 不转义，agent 一眼就能读。
                    using var document = JsonDocument.Parse(raw);
                    raw = JsonSerializer.Serialize(document.RootElement, ReadableJsonOptions);
                }
                catch (Exception)
                {
                    // 手改坏了就照原样给，至少内容还在。
                }

                // 外层必须是单行：传输层按行读，WriteIndented 会把回执拆成多行、CLI 拿到的只有一个「{」。
                // 缩进只作用在 message 里面那段报告正文上。
                return JsonSerializer.Serialize(new ResponseDto(true, raw), JsonOptions);
            }

            var files = directory.GetFiles("*.json")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(Math.Clamp(limit, 1, 60))
                .ToList();
            if (files.Count == 0)
            {
                return JsonSerializer.Serialize(new ResponseDto(true, "接管目录是空的。"), JsonOptions);
            }

            var lines = new List<string> { $"接管记录  {TakeoverDirectory}（最近 {files.Count} 次）" };
            foreach (var file in files)
            {
                lines.Add("  " + SummarizeTakeoverFile(file));
            }

            return JsonSerializer.Serialize(new ResponseDto(true, string.Join('\n', lines)), JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new ResponseDto(false, "读接管记录失败：" + ex.Message), JsonOptions);
        }
    }

    /// <summary>把一份报告压成一行：时间 · 这次是谁开的 · 几分钟 · 一句变化。</summary>
    private static string SummarizeTakeoverFile(FileInfo file)
    {
        var id = Path.GetFileNameWithoutExtension(file.Name);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file.FullName));
            var root = document.RootElement;
            var start = root.TryGetProperty("startedAt", out var s) ? s.GetString() : null;
            var seconds = root.TryGetProperty("heldSeconds", out var h) ? h.GetInt32() : 0;
            var auto = root.TryGetProperty("auto", out var a) && a.ValueKind == JsonValueKind.True;
            var summary = root.TryGetProperty("summary", out var sum) ? sum.GetString() : null;
            var when = DateTime.TryParse(start, out var parsed) ? parsed.ToString("MM-dd HH:mm:ss") : id;
            return $"{when}  {(auto ? "自动" : "手动")}  {seconds} 秒  {summary}";
        }
        catch (Exception)
        {
            return id + "  （读不出来，文件可能被改过）";
        }
    }

    /// <summary>把一段值截到几十字：diff 里只留一眼能看懂的部分，别把整段 JSON 塞回执。</summary>
    private static string Shorten(string value, int max = 40)
    {
        var text = value.Replace('\r', ' ').Replace('\n', ' ');
        return text.Length <= max ? text : text[..max] + "…";
    }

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

    private string Execute(string command, JsonElement arguments, string? caller = null)
    {
        switch (command)
        {
            case Commands.Status:
                // 会话还在、但 Agent 进程没了（被任务管理器结束、崩了）：命令会立刻失败而不是超时，
                // 超时自愈根本轮不到。这里补一只手，谁先来看状态谁就把 Agent 拉回来。
                EnsureAgentAlive();

                string? lastCommand;
                long lastCommandAt;
                string? lastAction;
                long lastActionAt;
                string? clientName;
                long clientAt;
                string? refusal;
                long refusalAt;
                string? refusalReason;
                lock (_activityGate)
                {
                    lastCommand = _lastCommand;
                    lastCommandAt = _lastCommandAt;
                    lastAction = _lastAction;
                    lastActionAt = _lastActionAt;
                    clientName = _lastClient;
                    clientAt = _lastClientAt;
                    refusal = _lastRefusal;
                    refusalAt = _lastRefusalAt;
                    refusalReason = _lastRefusalReason;
                }

                var ownerUntil = Volatile.Read(ref _ownerUntilTicks);
                var humanOwned = ownerUntil > DateTime.UtcNow.Ticks;

                // 会话已经跑起来了：agent 那条 start 请求算是办完了，别让控制台再建一次。
                if (_controller.State is SessionState.Running && Volatile.Read(ref _startRequestedAt) != 0)
                {
                    Volatile.Write(ref _startRequestedAt, 0);
                }

                var startRequestedAt = Volatile.Read(ref _startRequestedAt);
                MaybeProbeAgentRtt();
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
                    OwnerSinceUnixMs: humanOwned
                        ? new DateTimeOffset(Volatile.Read(ref _ownerSinceTicks), TimeSpan.Zero).ToUnixTimeMilliseconds()
                        : 0,
                    LeaseUntilUnixMs: Volatile.Read(ref _leaseUntilTicks) > DateTime.UtcNow.Ticks
                        ? new DateTimeOffset(Volatile.Read(ref _leaseUntilTicks), TimeSpan.Zero).ToUnixTimeMilliseconds()
                        : 0,
                    LeaseOwner: Volatile.Read(ref _leaseUntilTicks) > DateTime.UtcNow.Ticks
                        ? Volatile.Read(ref _leaseOwner)
                        : null,
                    QueuedCommands: Volatile.Read(ref _queued),
                    HostWorkingSetMb: (int)(Environment.WorkingSet / (1024 * 1024)),
                    AgentRttMs: Volatile.Read(ref _lastAgentRttMs),
                    LastCommandMs: Volatile.Read(ref _lastCommandMs),
                    Watchdog: _watchdogEnabled
                        ? (_watchdogNote ?? $"开着（静默 {_watchdogIdleSeconds} 秒且画面在动就交回人）")
                        : "关",
                    AgentRecovery: _agentRecoveryNote,
                    LastRefusal: refusal,
                    LastRefusalAtUnixMs: refusalAt,
                    LastRefusalReason: refusalReason,
                    StartRequestedAtUnixMs: startRequestedAt,
                    Paused: humanOwned,
                    TakeoverId: humanOwned ? _takeoverId : null,
                    TakeoverAuto: humanOwned && _ownerAuto,
                    LastTakeoverId: _lastTakeoverId,
                    LastTakeoverEndedAtUnixMs: _lastTakeoverEndedAtUnixMs,
                    LastTakeoverSeconds: _lastTakeoverSeconds,
                    LastTakeoverAuto: _lastTakeoverAuto,
                    LastTakeoverNote: _lastTakeoverNote,
                    BackgroundHost: _onDemandSession,
                    AgentActive: _agentActive);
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
                // takeover report [--id xxx]：把过去几次"人干了什么"翻出来。
                if (OptionalString(arguments, "action") is { } reportAction
                    && reportAction is "report" or "list")
                {
                    var reportLimit = arguments.ValueKind == JsonValueKind.Object
                                      && arguments.TryGetProperty("limit", out var limitValue)
                                      && limitValue.ValueKind == JsonValueKind.Number
                        ? limitValue.GetInt32()
                        : 20;
                    return ReadTakeoverReports(OptionalString(arguments, "id"), reportLimit);
                }

                var released = arguments.ValueKind == JsonValueKind.Object
                               && arguments.TryGetProperty("released", out var releasedValue)
                               && releasedValue.ValueKind == JsonValueKind.True;
                if (released)
                if (released)
                {
                    // 和定时器共用一把锁：两边同时进只会有一个真的收尾，不会落两份报告。
                    if (Interlocked.CompareExchange(ref _ownerFinishBusy, 1, 0) != 0)
                    {
                        return JsonSerializer.Serialize(new ResponseDto(false, "上一段接管正在收尾，等一秒再交回。"), JsonOptions);
                    }

                    try
                    {
                        var (receipt, _) = FinishTakeover();
                        return JsonSerializer.Serialize(new ResponseDto(true, receipt), JsonOptions);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _ownerFinishBusy, 0);
                    }
                }


                var seconds = arguments.ValueKind == JsonValueKind.Object
                              && arguments.TryGetProperty("seconds", out var secondsValue)
                    ? Math.Clamp(secondsValue.GetInt32(), 5, 3600)
                    : 120;
                var reason = OptionalString(arguments, "reason");
                var auto = arguments.ValueKind == JsonValueKind.Object
                           && arguments.TryGetProperty("auto", out var autoValue)
                           && autoValue.ValueKind == JsonValueKind.True;

                // 手动接管一律另起一段。前面那段自动接管可能还挂着（人一直在动、或者刚到期还没轮到定时器），
                // 直接续上去会让新回执继承旧 id 和旧开始时刻，报出 680 / 1456 秒这种数。
                if (!auto && Volatile.Read(ref _ownerSinceTicks) != 0)
                {
                    _log("手动接管前，先把上一段自动接管收尾");
                    FinishTakeover();
                }

                // 开段之前先把到期时间写进去：拍快照要几百毫秒，这段时间里每秒跑一次的
                // 到期检查只要看到 since 有值、until 还是 0，就会把刚开的接管当场收掉（实测踩过）。
                Volatile.Write(ref _ownerUntilTicks, DateTime.UtcNow.AddSeconds(seconds).Ticks);

                var resumed = Volatile.Read(ref _ownerSinceTicks) != 0;

                // 新一段接管才拍快照：人还在操作时又动了一下，只是把到期时间往后推，
                // 不能把"接手前"的画面覆盖成"操作中"的画面。
                if (!resumed)
                {
                    Volatile.Write(ref _ownerSinceTicks, DateTime.UtcNow.Ticks);
                    Volatile.Write(ref _ownerTouched, 0);
                    _takeoverId = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    _ownerAuto = auto;

                    // 人接手了画面：先把 agent 的指示圈收掉，别让人以为自己接管了圈还在。
                    MutePointer(true);

                    _ownerBeforeWindows = SnapshotWindowTitles();
                    _ownerBeforeForeground = SnapshotForegroundTitle();
                    _ownerBeforeUia = SnapshotUiaValues();
                    _ownerBeforeShot = SnapshotShot("takeover-before-" + _takeoverId);
                    StartFrameSampling(_takeoverId);
                }
                else if (auto && _takeoverId is null)
                {
                    _takeoverId = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    _ownerAuto = true;
                }

                // 记"人真的动过手"：
                // - auto=true 本身就意味着控制台检测到键鼠落在画面上才发的，即使是这一段的第一次；
                // - 原本就有接管、又收到一次，说明人还在动（滑动续期）。
                // 手动 takeover 且只有这一次，算"没动手"——人只是把座位要过去，还没碰。
                if (auto || resumed)
                {
                    Volatile.Write(ref _ownerTouched, 1);
                }

                Volatile.Write(ref _ownerUntilTicks, DateTime.UtcNow.AddSeconds(seconds).Ticks);
                Volatile.Write(ref _ownerLastTouchTicks, DateTime.UtcNow.Ticks);
                _ownerReason = reason ?? (auto ? "检测到人工操作画面" : null);
                _log((auto ? "自动接管" : "人工接管") + $" {seconds} 秒"
                     + (_ownerReason is null ? string.Empty : "：" + _ownerReason));
                return JsonSerializer.Serialize(new ResponseDto(true,
                    (auto ? "已接管" : "人工接管") + $" {seconds} 秒"
                    + (_ownerReason is null ? string.Empty : $"（{_ownerReason}）")
                    + "。这期间 agent 的点击/输入会被拒，到点自动交回；提前交回用 agentdesk-cli takeover --release（MCP：agentdesk_takeover release=true）。"
                    + (auto ? "交还时会把「你动了哪儿」一起告诉 agent。" : string.Empty)),
                    JsonOptions);
            }

            case Commands.Lease:
            {
                var action = (OptionalString(arguments, "action") ?? "status").ToLowerInvariant();
                var hasTtl = false;
                var ttlGiven = 0;
                if (arguments.ValueKind == JsonValueKind.Object
                    && arguments.TryGetProperty("ttl", out var ttlValue)
                    && ttlValue.ValueKind == JsonValueKind.Number)
                {
                    hasTtl = true;
                    ttlGiven = Math.Clamp(ttlValue.GetInt32(), 10, 3600);
                }

                // renew 不写 --ttl 时沿用上一次的 TTL，不要偷偷改成 120：
                // 实测 acquire 60 → renew 变 120，人还以为续了 60，多占了一分钟没人知道。
                var ttl = hasTtl
                    ? ttlGiven
                    : action is "renew" ? Volatile.Read(ref _leaseTtlSeconds) : 120;
                var me = caller ?? "匿名";
                var now = DateTime.UtcNow;

                if (action is "status" or "who")
                {
                    var until = Volatile.Read(ref _leaseUntilTicks);
                    var holder = Volatile.Read(ref _leaseOwner);
                    var live = until > now.Ticks && !string.IsNullOrEmpty(holder);
                    var left = live ? (int)Math.Max(1, (until - now.Ticks) / TimeSpan.TicksPerSecond) : 0;
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        message = live
                            ? $"座位由「{holder}」持有，还剩 {left} 秒。"
                            : "座位空闲，谁都可以 acquire。",
                        data = new
                        {
                            held = live,
                            owner = live ? holder : null,
                            remainingSeconds = left,
                            untilUnixMs = live ? new DateTimeOffset(until, TimeSpan.Zero).ToUnixTimeMilliseconds() : 0,
                            you = me,
                        },
                    }, JsonOptions);
                }

                if (action is "release" or "off")
                {
                    var holder = Volatile.Read(ref _leaseOwner);
                    if (!string.IsNullOrEmpty(holder)
                        && !string.Equals(holder, me, StringComparison.OrdinalIgnoreCase))
                    {
                        return JsonSerializer.Serialize(new ResponseDto(false,
                            $"座位在「{holder}」手里，只有它能释放（同名调用才行）。"), JsonOptions);
                    }

                    Volatile.Write(ref _leaseUntilTicks, 0);
                    Volatile.Write(ref _leaseOwner, null);
                    _log($"租约释放：{me}");
                    return JsonSerializer.Serialize(new ResponseDto(true, $"座位已释放（{me}）。"), JsonOptions);
                }

                // acquire / renew
                var currentUntil = Volatile.Read(ref _leaseUntilTicks);
                var currentOwner = Volatile.Read(ref _leaseOwner);
                var held = currentUntil > now.Ticks && !string.IsNullOrEmpty(currentOwner);
                if (held && !string.Equals(currentOwner, me, StringComparison.OrdinalIgnoreCase))
                {
                    var left = Math.Max(1, (currentUntil - now.Ticks) / TimeSpan.TicksPerSecond);
                    _log($"seat_busy：{me} 想租，{currentOwner} 还占着");
                    return JsonSerializer.Serialize(new ResponseDto(false,
                        $"seat_busy：座位被「{currentOwner}」占用，还剩 {left} 秒。等它释放再试；"
                        + "硬抢没用，动手时一样会被拒。"), JsonOptions);
                }

                var newUntil = now.AddSeconds(ttl).Ticks;
                Volatile.Write(ref _leaseUntilTicks, newUntil);
                Volatile.Write(ref _leaseOwner, me);
                Volatile.Write(ref _leaseTtlSeconds, ttl);
                _log($"租约{(held ? "续期" : "获取")}：{me}，{ttl} 秒");
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    message = $"座位归你（{me}），{ttl} 秒后自动失效；开工期间记得 renew，别干到一半过期。",
                    data = new
                    {
                        owner = me,
                        ttlSeconds = ttl,
                        untilUnixMs = new DateTimeOffset(newUntil, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                    },
                }, JsonOptions);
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
                if (_controller.State == SessionState.LoggingOff)
                {
                    return JsonSerializer.Serialize(new ResponseDto(false, "分身正在注销，尚未确认退出。"), JsonOptions);
                }

                if (_controller.State is SessionState.Enabling or SessionState.Connecting
                    or SessionState.WaitingForSession or SessionState.Ready or SessionState.Launching)
                {
                    return JsonSerializer.Serialize(new ResponseDto(false, "分身正在启动，等启动完成再注销。"), JsonOptions);
                }

                var loggedOff = _controller.Logoff();
                return JsonSerializer.Serialize(new ResponseDto(loggedOff, loggedOff ? "已注销" :
                    _controller.LastError ?? "会话状态已变化，注销尚未完成。"), JsonOptions);

            case Commands.Shutdown:
                _shutdown();
                return JsonSerializer.Serialize(new ResponseDto(true, "正在退出"), JsonOptions);

            case Commands.Start:
                if (_controller.State is SessionState.Running)
                {
                    return JsonSerializer.Serialize(new ResponseDto(true,
                        $"会话已经在跑（子会话 {_controller.ChildSessionId}），直接用就行，不用重建。"), JsonOptions);
                }

                // 正在起的路上（Launching / Connecting / Preparing…）再来一条 start 只会让控制台
                // 把 RDP 控件按 0 ms 重建一遍，重建完连不上，画面在「正在连接画面…」卡两分钟。
                // 这里直接告诉调用方"别催，等着"，不写挂号字段。
                if (_controller.State is SessionState.Enabling or SessionState.Connecting
                    or SessionState.WaitingForSession or SessionState.Ready or SessionState.Launching)
                {
                    return JsonSerializer.Serialize(new ResponseDto(true,
                        $"会话正在启动中（{_controller.State}），别重复请求。用 status 看进度，"
                        + "或者 agentdesk-cli ensure --timeout 40 等它起好。"), JsonOptions);
                }

                if (_onDemandSession)
                {
                    _ = StartOnDemandAsync();
                    if (_controller.State == SessionState.Failed)
                    {
                        return JsonSerializer.Serialize(new ResponseDto(false, _controller.LastError), JsonOptions);
                    }

                    return JsonSerializer.Serialize(new ResponseDto(true,
                        "已请求 Host 在后台启动子会话，用 status 查看进度。"), JsonOptions);
                }

                // 前台模式由控制台连接，先确认有人接这条请求。
                // 刚被控制台重启起来的 Host 还没被轮询过（_consoleSeenAt 是 0），
                // 这时候给它两秒半等第一次轮询，别一口咬定"控制台没在跑"。
                if (Volatile.Read(ref _consoleSeenAt) == 0)
                {
                    var waited = 0;
                    while (waited < 2500 && Volatile.Read(ref _consoleSeenAt) == 0)
                    {
                        Thread.Sleep(100);
                        waited += 100;
                    }
                }

                var consoleAge = Volatile.Read(ref _consoleSeenAt) == 0
                    ? long.MaxValue
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Volatile.Read(ref _consoleSeenAt);
                if (consoleAge > 5000)
                {
                    _log("收到 start，但控制台已经 " + (consoleAge == long.MaxValue ? "从未" : consoleAge + " ms") + "没来轮询，拒绝挂号");
                    return JsonSerializer.Serialize(new ResponseDto(false,
                        "控制台没在跑，这条请求没人接。先把 AgentDesk 控制台打开（收在托盘里也算），再 start。"
                        + "当前是前台模式，需要控制台连接画面。"), JsonOptions);
                }

                Volatile.Write(ref _startRequestedAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                _log($"收到 start：当前 {_controller.State}，已请求控制台建会话");

                return JsonSerializer.Serialize(new ResponseDto(true,
                    $"已请求控制台建一个分身（当前状态 {_controller.State}）。"
                    + "控制台在跑，十秒左右就会建好；用 status 看状态，"
                    + "或者 agentdesk-cli ensure --timeout 40 等它起好。"), JsonOptions);

            case Commands.Environment:
                return JsonSerializer.Serialize(_probe.Collect((int)_controller.ChildSessionId), JsonOptions);

            case Commands.Occupant:
            {
                var occupants = SessionOccupancy.Find();
                var message = occupants.Count == 0
                    ? "没找到别的程序在抢子会话。"
                    : $"有 {occupants.Count} 个程序加载着 RDP 控件：{string.Join("、", occupants.Select(o => o.Name + " " + o.Pid))}。";
                return JsonSerializer.Serialize(new OccupantDto(true, message, occupants), JsonOptions);
            }

            case Commands.KickOccupant:
            {
                var targetPid = arguments.ValueKind == JsonValueKind.Object
                                && arguments.TryGetProperty("pid", out var pidValue)
                                && pidValue.ValueKind == JsonValueKind.Number
                    ? pidValue.GetInt32()
                    : 0;
                var (kicked, kickMessage) = SessionOccupancy.Kick(targetPid);
                return JsonSerializer.Serialize(new ResponseDto(kicked, kickMessage), JsonOptions);
            }

            case Commands.YieldSurface:
            {
                // 控制台要画面了：Host 松开自己的控件，会话转 Disconnected，控制台才连得上。
                var expectedId = arguments.ValueKind == JsonValueKind.Object &&
                    arguments.TryGetProperty("sessionId", out var expected) && expected.TryGetUInt32(out var expectedSession)
                    ? expectedSession : _controller.ChildSessionId;
                var yielded = _controller.YieldSurface(expectedId);
                return JsonSerializer.Serialize(new ResponseDto(yielded, yielded
                    ? "画面已让出，控制台可以连了。"
                    : "画面没让出来，控制台可能还是连不上（看 host.log）。"), JsonOptions);
            }

            case Commands.SessionState:
                // 状态名直接放在 message 里：调用方只关心那一个字符串，不值得再定义一个 DTO。
                return JsonSerializer.Serialize(
                    new ResponseDto(true, _controller.SessionStateName), JsonOptions);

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
                // rect 是"只截这一块"；原样透传，Agent 自己裁。
                var rect = arguments.ValueKind == JsonValueKind.Object
                           && arguments.TryGetProperty("rect", out var rectArg)
                           && rectArg.ValueKind == JsonValueKind.Object
                    ? rectArg
                    : (JsonElement?)null;
                return Forward(AgentCommands.Capture, new { path = shotPath, maxWidth, rect });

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
                    verifyMs = Int(arguments, "verifyMs"),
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

                // 用共享读打开：源文件常被记事本、预览器、别的编辑器一起拿着，
                // File.Copy 遇到这种会直接 IOException，这里只要能读就行。
                try
                {
                    using (var source = new FileStream(from, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite | FileShare.Delete))
                    using (var target = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        source.CopyTo(target);
                    }
                }
                catch (IOException exception)
                {
                    return JsonSerializer.Serialize(new ResponseDto(false,
                        $"复制失败：{exception.Message}。源文件可能被别的程序独占写，另存一份再试。"), JsonOptions);
                }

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

            case Commands.AgentUiaClick:
                return Forward(AgentCommands.UiaClick, new
                {
                    name = OptionalString(arguments, "name"),
                    automationId = OptionalString(arguments, "automationId") ?? OptionalString(arguments, "id"),
                    window = OptionalString(arguments, "window"),
                    type = OptionalString(arguments, "type"),
                    index = Int(arguments, "index"),
                    action = OptionalString(arguments, "action"),
                });

            case Commands.AgentWaitUia:
                return Forward(AgentCommands.WaitUia, new
                {
                    name = OptionalString(arguments, "name"),
                    automationId = OptionalString(arguments, "automationId") ?? OptionalString(arguments, "id"),
                    window = OptionalString(arguments, "window"),
                    type = OptionalString(arguments, "type"),
                    timeoutMs = Int(arguments, "timeoutMs") is 0 ? 8000 : Int(arguments, "timeoutMs"),
                    intervalMs = Int(arguments, "intervalMs") is 0 ? 250 : Int(arguments, "intervalMs"),
                    disappear = arguments.TryGetProperty("disappear", out var disappear)
                                && disappear.ValueKind == JsonValueKind.True,
                });

            case Commands.AgentCaptureAnnotated:
            {
                var annotatedPath = OptionalString(arguments, "path")
                                    ?? Path.Combine(_shotDirectory, $"annotated-{DateTime.Now:HHmmssfff}.png");
                return Forward(AgentCommands.CaptureAnnotated, new
                {
                    path = annotatedPath,
                    maxWidth = Int(arguments, "maxWidth") is 0 ? 1280 : Int(arguments, "maxWidth"),
                    window = OptionalString(arguments, "window"),
                    limit = Int(arguments, "limit") is 0 ? 24 : Int(arguments, "limit"),
                });
            }

            case Commands.AgentOcr:
                return Forward(AgentCommands.Ocr, new
                {
                    path = OptionalString(arguments, "path")
                           ?? Path.Combine(_shotDirectory, $"ocr-{DateTime.Now:HHmmssfff}.png"),
                    find = OptionalString(arguments, "find"),
                    window = OptionalString(arguments, "window"),
                    pid = Int(arguments, "pid"),
                    maxWidth = Int(arguments, "maxWidth") is 0 ? 1600 : Int(arguments, "maxWidth"),
                    annotate = !(arguments.TryGetProperty("annotate", out var ocrAnnotate)
                                 && ocrAnnotate.ValueKind == JsonValueKind.False),
                });

            case Commands.AgentWindow:
                return Forward(AgentCommands.Window, new
                {
                    title = OptionalString(arguments, "title"),
                    handle = arguments.TryGetProperty("handle", out var handle) ? handle.GetInt64() : 0,
                    action = OptionalString(arguments, "action") ?? "activate",
                    x = Int(arguments, "x"),
                    y = Int(arguments, "y"),
                    width = Int(arguments, "width"),
                    height = Int(arguments, "height"),
                    force = arguments.ValueKind == JsonValueKind.Object
                            && arguments.TryGetProperty("force", out var windowForce)
                            && windowForce.ValueKind == JsonValueKind.True,
                });

            case Commands.AgentKeepAwake:
                return Forward(AgentCommands.KeepAwake, new
                {
                    enabled = !(arguments.TryGetProperty("enabled", out var awakeEnabled)
                                && awakeEnabled.ValueKind == JsonValueKind.False),
                    seconds = Int(arguments, "seconds"),
                });

            case Commands.PullFile:
            {
                // 子会话和主会话共用同一个文件系统，取文件就是复制回去；顺便核对确实取到了。
                var from = OptionalString(arguments, "from");
                if (string.IsNullOrWhiteSpace(from) || !File.Exists(from))
                {
                    return JsonSerializer.Serialize(new ResponseDto(false, "子会话里的源文件不存在：" + from), JsonOptions);
                }

                var to = OptionalString(arguments, "to");
                if (string.IsNullOrWhiteSpace(to))
                {
                    to = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        "Downloads",
                        Path.GetFileName(from));
                }
                else if (Directory.Exists(to))
                {
                    // --to 给的是个目录（比如 C:\Test），把源文件名接在后面，
                    // 别把目录当成文件路径硬拷——那样只会报"目标是目录"。
                    to = Path.Combine(to, Path.GetFileName(from));
                }

                var folder = Path.GetDirectoryName(to);
                if (!string.IsNullOrEmpty(folder))
                {
                    Directory.CreateDirectory(folder);
                }

                File.Copy(from, to, overwrite: true);
                var info = new FileInfo(to);
                return JsonSerializer.Serialize(new ResponseDto(true,
                    $"已取回 {info.Length:N0} 字节 → {info.FullName}"), JsonOptions);
            }

            case Commands.Watchdog:
            {
                var watchdogOn = arguments.TryGetProperty("enabled", out var watchdogEnabled)
                                 && watchdogEnabled.ValueKind == JsonValueKind.True;
                var idle = Int(arguments, "idleSeconds");
                ApplyWatchdog(watchdogOn, idle is 0 ? _watchdogIdleSeconds : idle);
                return JsonSerializer.Serialize(new ResponseDto(true,
                    watchdogOn
                        ? $"看门狗已开：agent 静默 {_watchdogIdleSeconds} 秒且画面还在动，就把控制权交回人（并记审计）。"
                        : "看门狗已关。"), JsonOptions);
            }

            case Commands.AgentUiaSet:
                return Forward(AgentCommands.UiaSet, new
                {
                    name = OptionalString(arguments, "name"),
                    automationId = OptionalString(arguments, "automationId") ?? OptionalString(arguments, "id"),
                    window = OptionalString(arguments, "window"),
                    type = OptionalString(arguments, "type"),
                    index = Int(arguments, "index"),
                    value = OptionalString(arguments, "value"),
                    range = OptionalString(arguments, "range"),
                    toggle = OptionalString(arguments, "toggle"),
                    expand = arguments.ValueKind == JsonValueKind.Object
                             && arguments.TryGetProperty("collapse", out var collapseFlag)
                             && collapseFlag.ValueKind == JsonValueKind.True
                        ? "collapse"
                        : OptionalString(arguments, "expand"),
                    scrollIntoView = arguments.ValueKind == JsonValueKind.Object
                                     && arguments.TryGetProperty("scrollIntoView", out var scrollFlag)
                                     && scrollFlag.ValueKind == JsonValueKind.True,
                });

            case Commands.AgentJobRun:
                return Forward(AgentCommands.JobRun, new
                {
                    path = OptionalString(arguments, "path"),
                    args = OptionalString(arguments, "args") ?? OptionalString(arguments, "arguments"),
                    timeout = Int(arguments, "timeout"),
                });

            case Commands.AgentJobList:
                return Forward(AgentCommands.JobList, new { });

            case Commands.AgentJobOutput:
                return Forward(AgentCommands.JobOutput, new
                {
                    id = Int(arguments, "id"),
                    offset = Int(arguments, "offset"),
                    tail = Int(arguments, "tail"),
                });

            case Commands.AgentJobCancel:
                return Forward(AgentCommands.JobCancel, new { id = Int(arguments, "id") });

            case Commands.AgentDisplay:
                return Forward(AgentCommands.Display, new
                {
                    width = Int(arguments, "width"),
                    height = Int(arguments, "height"),
                    bits = Int(arguments, "bits"),
                    hz = Int(arguments, "hz"),
                    reset = arguments.ValueKind == JsonValueKind.Object
                            && arguments.TryGetProperty("reset", out var resetFlag)
                            && resetFlag.ValueKind == JsonValueKind.True,
                });

            case Commands.AgentPs:
                return Forward(AgentCommands.Ps, new
                {
                    name = OptionalString(arguments, "name"),
                });

            case Commands.AgentKill:
                return Forward(AgentCommands.Kill, new
                {
                    pid = Int(arguments, "pid"),
                    name = OptionalString(arguments, "name"),
                    all = arguments.ValueKind == JsonValueKind.Object
                          && arguments.TryGetProperty("all", out var killAll)
                          && killAll.ValueKind == JsonValueKind.True,
                    force = arguments.ValueKind == JsonValueKind.Object
                            && arguments.TryGetProperty("force", out var killForce)
                            && killForce.ValueKind == JsonValueKind.True,
                    tree = arguments.ValueKind == JsonValueKind.Object
                           && arguments.TryGetProperty("tree", out var killTree)
                           && killTree.ValueKind == JsonValueKind.True,
                });

            case Commands.Pointer:
                return Forward(AgentCommands.Pointer, new
                {
                    size = arguments.ValueKind == JsonValueKind.Object
                           && arguments.TryGetProperty("size", out var pointerSize)
                           && pointerSize.ValueKind == JsonValueKind.Number
                        ? pointerSize.GetInt32()
                        : (int?)null,
                    enabled = arguments.ValueKind == JsonValueKind.Object
                              && arguments.TryGetProperty("enabled", out var pointerEnabled)
                        ? pointerEnabled.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            _ => (bool?)null,
                        }
                        : null,
                });

            default:
                return JsonSerializer.Serialize(new ResponseDto(false, "未知命令：" + command), JsonOptions);
        }
    }

    /// <summary>
    /// status 里的 agentRttMs 只有真正转发过命令才会有值，会话空闲时一直是 -1，看着像坏了。
    /// 这里按 30 秒的间隔补一次 ping：只有会话在跑才探，探不到就保留旧值，别让 status 卡在超时上。
    /// </summary>
    private void MaybeProbeAgentRtt()
    {
        if (_controller.State is not SessionState.Running)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _agentRttAt) < 30_000)
        {
            return;
        }

        // 先记时刻：探活失败时也要等下一个窗口再试，不能每轮 status 都去撞 2 秒超时。
        Volatile.Write(ref _agentRttAt, now);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _agent.Send(AgentCommands.Ping, new { }, 2000);
            watch.Stop();
            Volatile.Write(ref _lastAgentRttMs, (int)watch.ElapsedMilliseconds);
        }
        catch (Exception)
        {
            // Agent 没连上 / 超时：保留上一次的值。
        }
    }

    /// <summary>
    /// 人接管画面期间把 agent 的指示圈临时收掉：人自己在动手，画面上还挂着圈只会让人以为是卡住了。
    /// 交回（接管结束）时再放开。这是临时状态，不改变用户自己的 --on/--off 选择。
    /// </summary>
    private void MutePointer(bool mute)
    {
        // 这条一旦丢了，Agent 那边就一直停在旧的静音状态：接管结束、圈再也回不来。
        // 所以不能只看"没抛异常"，得看回执 ok；失败补一次，还不行就写日志留痕。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var reply = Forward(AgentCommands.Pointer, new { mute });
                if (ReplyOk(reply))
                {
                    return;
                }

                _log($"指示圈{(mute ? "静音" : "放开")}被拒（第 {attempt + 1} 次）：{reply}");
            }
            catch (Exception ex)
            {
                _log("转发指示圈静音失败：" + ex.Message);
            }

            Thread.Sleep(200);
        }
    }

    /// <summary>Agent 的回执是不是 ok=true。解析失败一律当失败处理。</summary>
    private static bool ReplyOk(string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("ok", out var ok)
                   && ok.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    private string Forward(string agentCommand, object? arguments)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var reply = _agent.Send(agentCommand, arguments, TimeoutFor(agentCommand, arguments));
            watch.Stop();
            Volatile.Write(ref _lastAgentRttMs, (int)watch.ElapsedMilliseconds);
            Volatile.Write(ref _agentRttAt, Environment.TickCount64);

            if (agentCommand is AgentCommands.Capture or AgentCommands.CaptureAnnotated or AgentCommands.Ocr)
            {
                PruneShots();
            }

            return reply;
        }
        catch (AgentTimeoutException timeout)
        {
            watch.Stop();
            _log($"转发 {agentCommand} 超时：{timeout.Message}");
            BeginAgentRecovery(timeout);
            return JsonSerializer.Serialize(new ResponseDto(false,
                $"{CommandText.Describe(agentCommand)}（{agentCommand}）超过 {timeout.TimeoutMs / 1000.0:0.#} 秒没回，"
                + "Agent 卡住了。已断开这条连接并在会话里重新拉起 Agent，大约 5 秒。"
                + "先跑 status 看到「Agent 运行中」再继续；这条命令的结果拿不到了。"), JsonOptions);
        }
        catch (Exception ex)
        {
            _log($"转发 {agentCommand} 失败：{ex}");

            // Agent 进程没了：连接是断的，命令会立刻失败，等不到超时。就地补一次重拉。
            if (_controller.State == SessionState.Running
                && ex is InvalidOperationException
                && (ex.Message.Contains("没连进来", StringComparison.Ordinal)
                    || ex.Message.Contains("连接已断开", StringComparison.Ordinal)))
            {
                BeginAgentRelaunch("Agent 掉线了（进程不在），正在会话里重新拉起");
                return JsonSerializer.Serialize(new ResponseDto(false,
                    "Agent 掉线了（进程不在），已经在会话里重新拉起，大约 5 秒。"
                    + "过几秒再试；这条命令没有执行，别当成已经做完了。"), JsonOptions);
            }

            // 参数错、状态不对这类，消息本身就是给人看的说明，别在前面糊一个异常类名。
            var text = ex is ArgumentException or InvalidOperationException or TimeoutException
                ? ex.Message
                : ex.GetType().Name + ": " + ex.Message;
            return JsonSerializer.Serialize(new ResponseDto(false, text), JsonOptions);
        }
    }

    /// <summary>
    /// 会话还活着、Agent 进程却没了：直接在这个会话里把 Agent 补回来。
    /// 跟"卡住"不是一条路——卡住是命令超时才发现，掉线是连接直接断，必须单独兜住。
    /// </summary>
    private void EnsureAgentAlive()
    {
        if (_controller.State != SessionState.Running || _agent.Status().Connected)
        {
            return;
        }

        if (DateTime.UtcNow.Ticks < Volatile.Read(ref _agentRetryAfterTicks))
        {
            return;
        }

        BeginAgentRelaunch("Agent 掉线了（进程不在），正在会话里重新拉起");
    }

    /// <summary>重拉 Agent：只跑一份，成功后在状态里挂 4 秒"刚自动恢复"。</summary>
    private void BeginAgentRelaunch(string note)
    {
        if (Interlocked.CompareExchange(ref _agentRecovering, 1, 0) != 0)
        {
            return;
        }

        _agentRecoveryNote = note;
        _log(note);

        _ = Task.Run(async () =>
        {
            var recovered = false;
            try
            {
                var relaunched = await _controller.RelaunchAgentAsync().ConfigureAwait(false);
                _log(relaunched ? "已重新拉起 Agent，等它连回来" : "重新拉起 Agent 失败（会话可能已经不在了）");

                for (var i = 0; i < 40; i++)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (_agent.Status().Connected)
                    {
                        recovered = true;
                        _log("Agent 已重新连入，恢复完成");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log("自动重新拉起 Agent 失败：" + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _agentRecovering, 0);

                if (recovered)
                {
                    _agentRecoveryNote = "刚自动恢复：Agent 掉线（进程不在），已重新拉起并连回";
                    _ = Task.Delay(4000).ContinueWith(_ =>
                    {
                        if (_agentRecoveryNote?.StartsWith("刚自动恢复") == true)
                        {
                            _agentRecoveryNote = null;
                        }
                    }, TaskScheduler.Default);
                }
                else
                {
                    _agentRecoveryNote = null;
                    // 没拉起来就别每次轮询都再撞一次，歇 30 秒。
                    Volatile.Write(ref _agentRetryAfterTicks, DateTime.UtcNow.AddSeconds(30).Ticks);
                }
            }
        });
    }

    /// <summary>
    /// 截图/OCR 每次都落一张 PNG，长期跑会无声吃满硬盘（实测 120 条命令涨 100 张、180 MB）。
    /// 每写 20 张扫一次目录：只留最近 200 张、总量 300 MB 以内，多的从最旧的删。
    /// </summary>
    private void PruneShots()
    {
        if (Interlocked.Increment(ref _shotWrites) % 10 != 0)
        {
            return;
        }

        try
        {
            var dir = new DirectoryInfo(_shotDirectory);
            if (!dir.Exists)
            {
                return;
            }

            var files = dir.GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            const long limit = 300L * 1024 * 1024;

            // 每 10 张才清一次，所以要给下一批留出余量：收到 190，目录里任何时候都超不过 200。
            const int keep = 190;

            for (var i = files.Count - 1; i >= 0; i--)
            {
                // 删掉第 i 个之后，还剩 i 个：两个条件都不超了就收手。
                if (i < keep && total <= limit)
                {
                    break;
                }

                total -= files[i].Length;
                try
                {
                    files[i].Delete();
                }
                catch (Exception)
                {
                    // 正被别的程序读着（agent 在看图），下一轮再删。
                }
            }
        }
        catch (Exception ex)
        {
            _log("清理截图目录失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 单条命令等多久算卡住。默认 8 秒，shell --wait N 按 N+5 秒算（它本来就要等进程退出）。
    /// AGENTDESK_CMD_TIMEOUT_MS 可以整体调小，排障和压测时用。
    /// </summary>
    private static int TimeoutFor(string agentCommand, object? arguments)
    {
        var configured = Environment.GetEnvironmentVariable("AGENTDESK_CMD_TIMEOUT_MS");
        var fallback = int.TryParse(configured, out var custom) && custom >= 200 ? custom : 8000;

        if (agentCommand == AgentCommands.Shell && arguments is not null)
        {
            var wait = arguments.GetType().GetProperty("wait")?.GetValue(arguments) as int?;
            if (wait is > 0)
            {
                return Math.Min(wait.Value + 5000, 180_000);
            }
        }

        return fallback;
    }

    /// <summary>
    /// Agent 卡死后的自愈：结束卡住的旧进程 → 在当前会话里重新拉起 Agent → 等它连回来。
    /// 只跑一份，恢复期间其它命令会立刻拿到"Agent 没连入"，不会再各等 8 秒。
    /// </summary>
    private void BeginAgentRecovery(AgentTimeoutException timeout)
    {
        if (Interlocked.CompareExchange(ref _agentRecovering, 1, 0) != 0)
        {
            return;
        }

        _agentRecoveryNote = $"Agent 卡在「{timeout.Command}」（{timeout.TimeoutMs / 1000.0:0.#} 秒没回），"
                             + "已断开连接，正在重新拉起";
        _log(_agentRecoveryNote);

        _ = Task.Run(async () =>
        {
            var recovered = false;
            try
            {
                // 卡死的旧进程先结束：它多半还在 UIA 里死等，留着会一直占着子会话的输入队列。
                if (timeout.AgentPid > 0)
                {
                    try
                    {
                        using var stuck = System.Diagnostics.Process.GetProcessById(timeout.AgentPid);
                        stuck.Kill();
                        _log($"已结束卡住的 Agent 进程 pid={timeout.AgentPid}");
                    }
                    catch (Exception ex)
                    {
                        _log($"结束旧 Agent 进程失败（可能已退出）：{ex.Message}");
                    }
                }

                var relaunched = await _controller.RelaunchAgentAsync().ConfigureAwait(false);
                _log(relaunched ? "已重新拉起 Agent，等它连回来" : "重新拉起 Agent 失败（会话可能已经不在了）");

                for (var i = 0; i < 40; i++)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (_agent.Status().Connected)
                    {
                        recovered = true;
                        _log("Agent 已重新连入，恢复完成");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log("自动恢复 Agent 失败：" + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _agentRecovering, 0);

                // 重拉一个进程通常只要半秒，而控制台一秒才轮询一次：note 立刻清掉，
                // 界面上一闪都看不见，人只会觉得"刚才怎么没反应"。成功时把结果多挂 4 秒。
                if (recovered)
                {
                    _agentRecoveryNote = $"刚自动恢复：Agent 卡在「{timeout.Command}」"
                                         + $"（{timeout.TimeoutMs / 1000.0:0.#} 秒没回），已重新拉起并连回";
                    _ = Task.Delay(4000).ContinueWith(_ =>
                    {
                        if (_agentRecoveryNote?.StartsWith("刚自动恢复") == true)
                        {
                            _agentRecoveryNote = null;
                        }
                    }, TaskScheduler.Default);
                }
                else
                {
                    _agentRecoveryNote = null;
                }
            }
        });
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

