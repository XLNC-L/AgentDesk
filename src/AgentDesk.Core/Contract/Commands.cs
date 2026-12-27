namespace AgentDesk.Core.Contract;

/// <summary>IPC 命令名。请求与响应均为单行 JSON。</summary>
public static class Commands
{
    /// <summary>查询 Host 与会话状态。</summary>
    public const string Status = "status";

    /// <summary>创建并启动子会话。</summary>
    public const string Start = "start";

    /// <summary>抓一张当前画面（Host 侧的 RDP 画面），返回 PNG 的文件路径。</summary>
    public const string Snapshot = "snapshot";

    /// <summary>屏蔽/放开本机鼠标键盘进入子会话。参数：<c>{"blocked":true}</c></summary>
    public const string SetInputBlock = "setInputBlock";

    /// <summary>
    /// 观看模式开关。参数：<c>{"enabled":true}</c>。
    /// 开启后 Host 会拒绝所有输入类命令（move/click/type/key），只保留抓帧与窗口枚举。
    /// </summary>
    public const string WatchMode = "watchMode";

    /// <summary>注销子会话并清理临时计划任务。</summary>
    public const string Logoff = "logoff";

    /// <summary>让 Host 退出（会先注销会话）。</summary>
    public const string Shutdown = "shutdown";

    /// <summary>环境自检：返回一串检查结论（含可否一键修复）。</summary>
    public const string Environment = "environment";

    /// <summary>环境自检的检查清单（只报 id 与中性标题，不跑检查），供控制台先摆出"待检查"行。</summary>
    public const string EnvironmentPlan = "environmentPlan";

    /// <summary>只跑一项检查。参数：<c>{"id":"termservice"}</c>。返回单条 <see cref="EnvironmentItemDto"/>。</summary>
    public const string EnvironmentCheck = "environmentCheck";

    /// <summary>执行一条一键修复。参数：<c>{"id":"child-sessions-enabled"}</c></summary>
    public const string EnvironmentFix = "environmentFix";

    // ---- 以下命令转发给子会话内的 Agent ----

    /// <summary>Agent 通道状态。</summary>
    public const string AgentStatus = "agentStatus";

    /// <summary>让 Agent 抓一张子会话真实桌面，返回 PNG 路径。</summary>
    public const string AgentCapture = "agentCapture";

    /// <summary>移动 Agent 的指针。参数：<c>{"x":0,"y":0}</c></summary>
    public const string AgentMove = "agentMove";

    /// <summary>点击。参数：<c>{"x":0,"y":0,"button":"left|right|middle","clicks":1}</c></summary>
    public const string AgentClick = "agentClick";

    /// <summary>拖拽。参数：<c>{"fromX":0,"fromY":0,"toX":0,"toY":0,"button":"left","steps":24}</c></summary>
    public const string AgentDrag = "agentDrag";

    /// <summary>读子会话剪贴板文本。</summary>
    public const string AgentClipboardGet = "agentClipboardGet";

    /// <summary>写子会话剪贴板文本。参数：<c>{"text":"..."}</c></summary>
    public const string AgentClipboardSet = "agentClipboardSet";

    /// <summary>把本机文件放进子会话可访问的位置。参数：<c>{"from":"...","to":"..."}</c></summary>
    public const string PushFile = "pushFile";

    /// <summary>
    /// 把控制权交给人工（或交回）。参数：<c>{"released":false,"seconds":120,"reason":"..."}</c>
    /// <para>
    /// 交接期间 agent 的输入命令一律被拒，到点自动交回；和长期开关 <see cref="WatchMode"/> 是两件事。
    /// </para>
    /// </summary>
    public const string Takeover = "takeover";

    /// <summary>读动作审计日志。参数：<c>{"tail":20}</c></summary>
    public const string Audit = "audit";

    /// <summary>
    /// 桌面座位租约：多个 agent 抢同一个子会话时，先拿到租约的才许动手，其余排队。
    /// 参数：<c>{"action":"acquire|renew|release|status","ttl":120,"reason":"..."}</c>。
    /// <para>
    /// 租约按调用方名字（<c>--client</c> / MCP 的 <c>AGENTDESK_CLIENT</c>）归属，
    /// 不做令牌传递：同名即同一席位。没租约时一切照旧，兼容单 agent 用法。
    /// </para>
    /// </summary>
    public const string Lease = "lease";

    /// <summary>滚轮。参数：<c>{"x":0,"y":0,"delta":120}</c>（正数向上、负数向下）</summary>
    public const string AgentWheel = "agentWheel";

    /// <summary>输入文本。参数：<c>{"text":"..."}</c></summary>
    public const string AgentType = "agentType";

    /// <summary>组合键。参数：<c>{"keys":"Ctrl+S"}</c></summary>
    public const string AgentKey = "agentKey";

    /// <summary>枚举子会话的顶层窗口。</summary>
    public const string AgentWindows = "agentWindows";

    /// <summary>枚举子会话的 UIA 控件树。参数：<c>{"depth":5,"max":200,"window":"标题片段"}</c></summary>
    public const string AgentUia = "agentUia";

    /// <summary>在子会话里启动程序。参数：<c>{"path":"notepad.exe","arguments":""}</c></summary>
    public const string AgentShell = "agentShell";

    /// <summary>按控件点击。参数：<c>{"name":"保存","automationId":"","window":"","index":0,"action":"auto"}</c></summary>
    public const string AgentUiaClick = "agentUiaClick";

    /// <summary>等控件出现/消失。参数：<c>{"name":"保存","timeoutMs":8000}</c></summary>
    public const string AgentWaitUia = "agentWaitUia";

    /// <summary>截图并给可操作控件编号。参数：<c>{"path":"...","window":"","limit":24}</c></summary>
    public const string AgentCaptureAnnotated = "agentCaptureAnnotated";
    public const string AgentOcr = "agentOcr";

    /// <summary>管窗口。参数：<c>{"title":"记事本","action":"activate|maximize|minimize|restore|close|move"}</c></summary>
    public const string AgentWindow = "agentWindow";

    /// <summary>保持子会话唤醒。参数：<c>{"enabled":true,"seconds":0}</c></summary>
    public const string AgentKeepAwake = "agentKeepAwake";

    /// <summary>把子会话里的文件取回本机。参数：<c>{"from":"...","to":"..."}</c></summary>
    public const string PullFile = "pullFile";

    /// <summary>看门狗开关。参数：<c>{"enabled":true,"idleSeconds":180}</c></summary>
    public const string Watchdog = "watchdog";

    /// <summary>列子会话里的进程。参数：<c>{"name":"chrome"}</c>（可选，按名字包含匹配）。</summary>
    public const string AgentPs = "agentPs";

    /// <summary>
    /// 结束子会话里的进程。参数：<c>{"pid":1234}</c> 或 <c>{"name":"chrome","all":false}</c>。
    /// 只作用于子会话，系统关键进程与 Host / Agent 自身会被拒。
    /// </summary>
    public const string AgentKill = "agentKill";

    /// <summary>
    /// 往控件里写值（ValuePattern / RangeValuePattern / ExpandCollapse / Toggle / ScrollItem），写完回读校验。
    /// 参数：<c>{"name":"用户名","value":"admin","range":42,"toggle":"on","expand":"expand","scrollIntoView":true}</c>
    /// </summary>
    public const string AgentUiaSet = "agentUiaSet";

    /// <summary>
    /// 起后台作业（不占命令通道）。参数：<c>{"path":"cmd.exe","args":"/c dir","timeout":60}</c>。
    /// </summary>
    public const string AgentJobRun = "agentJobRun";

    /// <summary>列后台作业。</summary>
    public const string AgentJobList = "agentJobList";

    /// <summary>取作业输出的一段。参数：<c>{"id":1,"offset":0,"tail":8000}</c>。</summary>
    public const string AgentJobOutput = "agentJobOutput";

    /// <summary>取消作业（连同子进程）。参数：<c>{"id":1}</c>。</summary>
    public const string AgentJobCancel = "agentJobCancel";

    /// <summary>
    /// 读/改子会话显示模式。参数：<c>{"width":1280,"height":720,"bits":32,"hz":60,"reset":false}</c>；
    /// 不带参数是读当前值，<c>reset</c> 是改回 Agent 启动时的值。
    /// </summary>
    public const string AgentDisplay = "agentDisplay";

    /// <summary>
    /// 谁在占着这个唯一的 RDP 子会话。参数：无。
    /// 返回本机所有加载了 mstscax、又不是 AgentDesk 自己的进程（比如别的应用的画中画）。
    /// </summary>
    public const string Occupant = "occupant";

    /// <summary>结束一个占用方。参数：<c>{"pid":30468}</c>。只认 <see cref="Occupant"/> 报过的 PID。</summary>
    public const string KickOccupant = "kickOccupant";

    /// <summary>
    /// 把画面让给控制台。参数：无。
    /// <para>
    /// 后台常驻时是 Host 自己连着子会话（控件是会话的载体）。一个子会话同时只接受一个 RDP 客户端，
    /// 控制台这时候直接连会撞"内部错误"（<c>ExtendedDisconnectReason=0</c>）并无限重试。
    /// 所以控制台连之前先发这条：Host 断开自己的控件，会话转成 Disconnected，
    /// 控制台再接上同一个会话。会话本身不动，Agent 照常在里头干活。
    /// </para>
    /// </summary>
    public const string YieldSurface = "yieldSurface";

    /// <summary>
    /// 子会话在 Windows 侧的状态名（<c>Active</c> / <c>Disconnected</c> / <c>None</c>）。参数：无。
    /// <para>
    /// 让出画面之后，会话要从 Active 转到 Disconnected，控制台才连得上。
    /// 这个转换是异步的、耗时不定（实测 1~10 秒），光靠固定等待不可靠，
    /// 所以控制台用这条命令盯着状态，一转到 Disconnected 就立刻去连。
    /// </para>
    /// </summary>
    public const string SessionState = "sessionState";

    /// <summary>
    /// 子会话里那个「agent 鼠标」指示圈。参数：<c>{"size":80,"enabled":true}</c>，两项都可省。
    /// <para>
    /// 它只是画给人看的：agent 每次移动 / 点击都会在目标位置亮一个洋红圆环。
    /// 画中画时控制台会把 <c>size</c> 调大一点，小画面里也看得清。
    /// </para>
    /// </summary>
    public const string Pointer = "pointer";
}

/// <summary>
/// 状态快照。
/// <para>
/// 后四个字段是给状态层用的"最近动态"：<see cref="LastCommand"/> 是最近一条有意义的命令
/// （含 <c>agentMove</c> / <c>agentWheel</c> 这类高频动作，它们不落日志但会更新这里），
/// <see cref="LastAction"/> 是最近一条"看得见结果"的动作（点击、输入、截屏、启动程序…）。
/// 时间戳统一是 Unix 毫秒，Surface 自己算"几秒前"，不用跟着刷新频率抖。
/// </para>
/// <para>
/// <see cref="ClientName"/> 是最近一个"不是控制台"的调用方（外部 agent 工具名），
/// 没接外部 agent 时为 null；控制台顶部据此显示"谁在操作"。
/// </para>
/// </summary>
public sealed record StatusDto(
    string State,
    int ChildSessionId,
    bool ChildSessionsEnabled,
    bool InputBlocked,
    bool WatchMode,
    string? LastError,
    string? LastCommand = null,
    long LastCommandAtUnixMs = 0,
    string? LastAction = null,
    long LastActionAtUnixMs = 0,
    string? ClientName = null,
    long ClientAtUnixMs = 0,
    string? Owner = null,
    long OwnerUntilUnixMs = 0,
    string? OwnerReason = null,
    int QueuedCommands = 0,
    int HostWorkingSetMb = 0,
    int AgentRttMs = -1,
    int LastCommandMs = 0,
    string? Watchdog = null,
    string? AgentRecovery = null,
    string? LastRefusal = null,
    long LastRefusalAtUnixMs = 0,
    string? LastRefusalReason = null,
    long StartRequestedAtUnixMs = 0,
    long OwnerSinceUnixMs = 0,
    long LeaseUntilUnixMs = 0,
    string? LeaseOwner = null,
    bool Paused = false,
    string? TakeoverId = null,
    bool TakeoverAuto = false,
    string? LastTakeoverId = null,
    long LastTakeoverEndedAtUnixMs = 0,
    int LastTakeoverSeconds = 0,
    bool LastTakeoverAuto = false,
    string? LastTakeoverNote = null,
    bool BackgroundHost = false,
    bool AgentActive = false);

/// <summary>一次性响应。</summary>
public sealed record ResponseDto(bool Ok, string? Message);

/// <summary>
/// 一条环境检查结论。<see cref="Level"/> 取 <c>ok</c> / <c>notice</c> / <c>warning</c> / <c>blocked</c>。
/// <see cref="Fixable"/> 为 true 时表示 Host 能直接修（修复动作按 <see cref="Id"/> 分发）。
/// </summary>
public sealed record EnvironmentItemDto(
    string Id,
    string Level,
    string Title,
    string Summary,
    string Detail,
    bool Fixable);

/// <summary>环境自检报告。</summary>
public sealed record EnvironmentReportDto(bool Elevated, string HostPath, IReadOnlyList<EnvironmentItemDto> Items);

/// <summary>检查清单里的一项：只有 id 和中性标题，还没跑检查。</summary>
public sealed record EnvironmentPlanItemDto(string Id, string Title);

/// <summary>占用 RDP 子会话的进程。</summary>
public sealed record OccupantDto(bool Ok, string Message, IReadOnlyList<OccupantDto.Row>? Occupants = null)
{
    /// <summary>占用方一行：pid、进程名、所在 Windows 会话、窗口标题、可执行文件路径。</summary>
    public sealed record Row(int Pid, string Name, int Session, string Title, string Path);
}

