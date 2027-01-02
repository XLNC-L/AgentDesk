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

internal sealed partial class IpcServer
{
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

                    (_ownerBeforeWindows, _ownerBeforeForeground) = SnapshotWindows();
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
                bool Flag(string key) => arguments.ValueKind == JsonValueKind.Object &&
                    arguments.TryGetProperty(key, out var flag) && flag.ValueKind == JsonValueKind.True;
                var inlinePreview = caller == IpcClient.ConsoleClient && Flag("inlinePreview");
                return Forward(AgentCommands.Capture, new
                {
                    path = shotPath, maxWidth, rect, inlinePreview, fingerprint = Flag("fingerprint")
                }, prune: !inlinePreview);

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
}
