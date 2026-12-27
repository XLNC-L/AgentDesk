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
        Def("agentdesk_logoff", "任务完成或用户要求注销时关闭桌面分身，收起画中画，保留后台服务。会关闭分身里的所有程序。先保存成果，确认没有人工接管、其他人使用或未完成作业。",
            Prop("allowDangerous", "boolean", "确认可关闭分身里的窗口后显式传 true。")),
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
        Def("agentdesk_ps", "列子会话里的进程：pid、名字、窗口标题、内存、启动时间。挂机挂出一堆实例时先看一眼。",
            Prop("name", "string", "只列名字包含这段的进程，例如 chrome")),
        Def("agentdesk_kill", "结束子会话里的进程。只动子会话内的，系统关键进程和 Agent 自身会被拒。",
            Prop("pid", "integer", "要结束的 pid；和 name 二选一"),
            Prop("name", "string", "按进程名结束（包含匹配）；同名多个默认只结束最大的那个"),
            Prop("all", "boolean", "同名的全部结束"),
            Prop("tree", "boolean", "连子进程一起结束"),
            Prop("force", "boolean", "允许结束 explorer（结束后子会话桌面会空掉）")),
        Def("agentdesk_wait", "等条件成立再继续：控件出现、窗口出现、窗口消失、会话状态、或画面不再变化。比 sleep 准。",
            Prop("uia", "string", "等这个控件出现（UIA 名字，比坐标稳）"),
            Prop("automationId", "string", "按自动化 id 等控件"),
            Prop("window", "string", "等这个窗口出现（标题包含即可）；和 uia 一起用时表示限定在这个窗口里找控件"),
            Prop("gone", "string", "等这个窗口消失；和 uia 一起用时表示等控件消失"),
            Prop("state", "string", "等会话状态变成这个值，例如 Running"),
            Prop("stable", "boolean", "等画面连续两次抓图完全一致"),
            Prop("timeoutSec", "integer", "最多等几秒，默认 30"),
            Prop("intervalMs", "integer", "多久查一次，默认 400")),
        Def("agentdesk_diff", "抓一张图并和基准图逐像素比，返回变化比例和变化区域 —— 用来确认自己的操作到底生效了没有。不给 since 就先存一张当基准。",
            Prop("since", "string", "基准图路径"),
            Prop("out", "string", "当前图另存路径"),
            Prop("threshold", "integer", "单像素三通道差超过多少才算变化，默认 8"),
            Prop("maxWidth", "integer", "缩放宽度，默认原尺寸")),
        Def("agentdesk_takeover", "把控制权交给人工 N 秒（到点自动交回），或立刻交回给 agent。人正在操作时你的点击会被拒，回执里有剩余秒数。人交回时会告诉你他动了多久、开了/关了哪些窗口、改了哪些控件，按新状态重看一遍再继续。action=\"report\" 可以查过去的接管记录。",
            Prop("seconds", "integer", "接管多少秒，默认 120"),
            Prop("reason", "string", "告诉对方为什么接管"),
            Prop("release", "boolean", "true 表示立刻交回"),
            Prop("action", "string", "填 report 查历史接管记录（配合 id / limit）"),
            Prop("id", "string", "查某一次接管的详情，编号从 report 列表里拿"),
            Prop("limit", "integer", "report 列多少条，默认 20")),
        Def("agentdesk_lease", "座位租约：多个 agent 共用一个子会话时，先租到的才许动手，其余会收到 seat_busy。一个人用可以不管；和别人抢的时候每次动手前 acquire，干久了续 renew，干完 release。",
            Prop("action", "string", "acquire（默认）/ renew / release / status"),
            Prop("ttl", "integer", "租多少秒，默认 120，最长 3600"),
            Prop("reason", "string", "干什么用，写进日志方便事后看")),
        Def("agentdesk_audit", "看最近谁做了什么：调用方、命令、成功与否、耗时。排查“刚才那步到底谁干的”时用。",
            Prop("tail", "integer", "最近多少条，默认 20")),
        Def("agentdesk_watch", "开关观看模式。开着的时候所有输入命令都会被拒（只看不动）。", Prop("enabled", "boolean", "true 开，false 关")),
        Def("agentdesk_uia_click", "按控件名字点，不靠坐标：优先用控件自己的 invoke/toggle/select 模式，界面挪了也不会点偏。比 click 稳得多，能用就用它。",
            Prop("name", "string", "控件名字（界面上显示的字，或 UIA 的 Name）"),
            Prop("automationId", "string", "控件的自动化 id；名字会重名时用它"),
            Prop("window", "string", "限定在哪个窗口里找（标题包含即可）"),
            Prop("type", "string", "限定控件类型，例如 Button / Edit / MenuItem"),
            Prop("index", "integer", "同一个名字有多个时点第几个，从 0 开始"),
            Prop("action", "string", "auto（默认）/ invoke / toggle / select / click")),
        Def("agentdesk_uia_set", "往控件里直接写值，不点坐标也不打字：走控件自己的 UIA 模式，写完回读校验。写不进去会明确说（只读 / 不支持 / 收下又忽略）。",
            Prop("name", "string", "控件名字"),
            Prop("automationId", "string", "控件自动化 id；名字重名时用它"),
            Prop("window", "string", "限定在哪个窗口里找（标题包含即可）"),
            Prop("type", "string", "限定控件类型，例如 Edit / Slider / CheckBox"),
            Prop("index", "integer", "同名多个时操作第几个，从 0 开始"),
            Prop("value", "string", "要写进输入框的文字（ValuePattern）"),
            Prop("range", "number", "要设的数值，滑块/进度条用（RangeValuePattern，超界自动夹到边界）"),
            Prop("toggle", "string", "开关：on / off / toggle（勾选框用）"),
            Prop("expand", "string", "expand 展开 / collapse 收起（树、折叠面板用）"),
            Prop("scrollIntoView", "boolean", "先滚进可视区再操作")),
        Def("agentdesk_job_run", "起后台作业：编译、下载、渲染这类几分钟的活，起来立刻返回作业号，不堵命令通道。",
            Prop("path", "string", "可执行文件路径或名字"),
            Prop("args", "string", "命令行参数"),
            Prop("timeout", "integer", "超时秒数，0 表示不限；到点连同子进程一起收掉")),
        Def("agentdesk_job_list", "列后台作业：状态、pid、已经留了多少输出。Agent 重启过的话旧作业就没了。"),
        Def("agentdesk_job_output", "取作业输出的一段。把上一次返回的 offset 带回来接着取，就不会重复，也不会漏。",
            Prop("id", "integer", "作业号"),
            Prop("offset", "integer", "从第几个字符开始，默认 0"),
            Prop("tail", "integer", "最多取多少字符，默认 8000")),
        Def("agentdesk_job_cancel", "取消作业，连同它的子进程一起收掉。",
            Prop("id", "integer", "作业号")),
        Def("agentdesk_display", "读子会话分辨率；给了 width/height 就是改，reset 改回 Agent 启动时的值。缩放（DPI）改不了，要注销才生效。",
            Prop("width", "integer", "宽，像素"), Prop("height", "integer", "高，像素"),
            Prop("bits", "integer", "色深，一般 32"), Prop("hz", "integer", "刷新率，RDP 虚拟屏用 60"),
            Prop("reset", "boolean", "改回 Agent 启动时的分辨率")),
        Def("agentdesk_wait_uia", "等某个控件出现（或消失），条件满足立刻返回。比 wait stable 准：不用猜等几秒。",
            Prop("name", "string", "控件名字"), Prop("automationId", "string", "控件自动化 id"),
            Prop("window", "string", "限定窗口"), Prop("gone", "boolean", "true 表示等它消失"),
            Prop("timeoutSec", "integer", "最多等几秒，默认 20")),
        Def("agentdesk_pull_file", "把子会话里的文件取回本机（和 push_file 相反）。不传 to 就放到 下载 目录。",
            Prop("from", "string", "子会话里的文件路径"), Prop("to", "string", "存到本机哪个路径"),
            Prop("allowDangerous", "boolean", "目标在系统目录时要显式传 true")),
        Def("agentdesk_window", "管窗口：切到前台、最大化、最小化、还原、关闭、移动。按标题找第一个可见的匹配窗口。",
            Prop("title", "string", "窗口标题（包含即可）"), Prop("handle", "integer", "已知句柄就直接给，比标题准"),
            Prop("action", "string", "activate / maximize / minimize / restore / close / move"),
            Prop("x", "integer", "move 时的 x"), Prop("y", "integer", "move 时的 y"),
            Prop("width", "integer", "move 时的宽"), Prop("height", "integer", "move 时的高"),
            Prop("force", "boolean", "标题带 * （有没保存的改动）时，close 必须显式传 true 才真关")),
        Def("agentdesk_keep_awake", "让子会话别休眠、别熄屏、别锁屏。跑长任务时开上，做完记得关。",
            Prop("enabled", "boolean", "true 开，false 关"), Prop("seconds", "integer", "开多少秒后自动关；0 表示一直开")),
        Def("agentdesk_watchdog", "看门狗：agent 静默但画面在动时，自动把控制权交回人（并记审计）。默认关。",
            Prop("enabled", "boolean", "true 开，false 关"), Prop("idleSeconds", "integer", "静默多少秒后开始盯，默认 180")),
        Def("agentdesk_annotated", "抓图并在图上给可操作控件画框编号，同时返回清单（编号、名字、类型、桌面坐标、可用动作）。不知道按钮叫什么时用它：看图选编号，再用清单里的 x/y 去 click。",
            Prop("window", "string", "只看这个窗口"), Prop("limit", "integer", "最多标几个，默认 24"),
            Prop("maxWidth", "integer", "缩放宽度，默认 1280")),
        Def("agentdesk_capture_rect", "只截桌面上一块矩形（像素）。看局部细节时比整屏省事。",
            Prop("x", "integer", "左上 x"), Prop("y", "integer", "左上 y"),
            Prop("width", "integer", "宽"), Prop("height", "integer", "高"),
            Prop("path", "string", "另存路径")),
        Def("agentdesk_who", "报上你是谁。控制台顶栏、审计日志、接管记录都按这个名字显示。第一次调用任何动作类工具之前先调一次；之后每条命令也可以带 who 参数单独指定。",
            Prop("name", "string", "你的名字，例如「豆包 · 整理表格」。不传就只回当前被认成谁")),
        Def("agentdesk_ocr", "认屏幕上的字（Windows 自带 OCR，中文）。UIA 里拿不到控件的自绘界面（QQ NT、Electron、游戏面板、纯画布）就靠它：返回每行文字和桌面坐标，另给一张画了框的标注图。",
            Prop("window", "string", "只认这个窗口（标题包含即可）；不给就整个桌面。窗口越小越快越准"),
            Prop("pid", "integer", "按进程 id 认窗口：播放器、编辑器这类标题跟着内容变的时候用这个，比标题可靠"),
            Prop("find", "string", "只要含这几个字的行；给了就额外返回 matches（已算好中心点坐标）"),
            Prop("maxWidth", "integer", "标注图缩放宽度，默认 1600"),
            Prop("annotate", "boolean", "要不要画标注图，默认 true")),
        Def("agentdesk_find_click", "按界面上的文字点击，完全不猜坐标：先 OCR 找到这几个字，再点这几个字自己的中心（不是整行中心，菜单一行挤着好几个项目也不会点错）。UIA 找不到控件时用这个，比看图估坐标稳。目标窗口不在前台时会拒点，除非 autoActivate=true。",
            Prop("text", "string", "界面上显示的文字，例如「登录」「查看」"),
            Prop("window", "string", "限定在哪个窗口里找（标题包含即可）"),
            Prop("pid", "integer", "按进程 id 限定窗口，标题会变的程序用这个"),
            Prop("autoActivate", "boolean", "目标不在前台时自动切过去重认再点，默认 false（不在前台就拒点）"),
            Prop("button", "string", "left / right / middle，默认 left"),
            Prop("clicks", "integer", "点几次，默认 1")),
    ];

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
        "agentdesk_wait_uia" => Send(caller, Commands.AgentWaitUia, new
        {
            name = Str(arguments, "name"),
            automationId = Str(arguments, "automationId"),
            window = Str(arguments, "window"),
            timeoutMs = (Int(arguments, "timeoutSec") ?? 20) * 1000,
            disappear = Bool(arguments, "gone"),
        }),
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

    private static (string Text, bool Failed) Wait(JsonElement arguments, string caller)
    {
        // 按控件等：交给 Agent 内部轮询，一次往返，比反复拉窗口列表准。
        var uiaName = Str(arguments, "uia");
        var uiaId = Str(arguments, "automationId");
        if (uiaName is not null || uiaId is not null)
        {
            return Send(caller, Commands.AgentWaitUia, new
            {
                name = uiaName,
                automationId = uiaId,
                window = Str(arguments, "window"),
                timeoutMs = Math.Max(1, Int(arguments, "timeoutSec") ?? 20) * 1000,
                disappear = Bool(arguments, "gone"),
            });
        }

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
        byte[]? previousPrint = null;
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
                // 不能拿整张 JPEG 的字节哈希比"画面有没有变"：子会话里任务栏时钟每秒走一下、
                // 光标一闪、壁纸动图一帧，哈希就全不同，--stable 永远等不到。
                // 改用 Agent 回的 64×36 灰度指纹（和过程帧一个口径），平均差小于阈值就算没动。
                var (captureText, _) = Send(caller, Commands.AgentCapture,
                    new { path = shot, maxWidth = 640, fingerprint = true });
                var print = FingerprintOf(captureText);
                if (print is not null)
                {
                    if (previousPrint is not null && SamePicture(previousPrint, print))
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
                    }

                    previousPrint = print;
                }
                else if (File.Exists(shot))
                {
                    // 老版本 Agent 不给指纹时退回哈希比，至少不会崩。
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
    private static byte[]? FingerprintOf(string captureResponse)
    {
        try
        {
            using var document = JsonDocument.Parse(captureResponse);
            if (!document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("fingerprint", out var print)
                || print.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var encoded = print.GetString();
            return string.IsNullOrWhiteSpace(encoded) ? null : Convert.FromBase64String(encoded);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>两张指纹比"变了多少比例的格子"，不到 3% 就算同一画面（时钟走一秒、光标闪一下都到不了）。</summary>
    private static bool SamePicture(byte[] left, byte[] right)
    {
        return Fingerprint.Same(left, right);
    }

    private static bool StatusIs(string caller, string wanted)
    {
        if (!HostWake.Ensure())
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
        if (!HostWake.Ensure())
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

            if (!root.TryGetProperty("data", out var data)
                || !data.TryGetProperty("matches", out var matches)
                || matches.ValueKind != JsonValueKind.Array
                || matches.GetArrayLength() == 0)
            {
                return (0, 0, 0, string.Empty, false, windowName, true, "这屏上没认出要点的文字。");
            }

            var title = windowName;
            var foreground = true;
            if (data.TryGetProperty("window", out var window) && window.ValueKind == JsonValueKind.Object)
            {
                if (window.TryGetProperty("title", out var titleValue) && titleValue.ValueKind == JsonValueKind.String)
                {
                    title = titleValue.GetString() ?? title;
                }

                if (window.TryGetProperty("foreground", out var fg)
                    && (fg.ValueKind == JsonValueKind.True || fg.ValueKind == JsonValueKind.False))
                {
                    foreground = fg.ValueKind == JsonValueKind.True;
                }
            }

            var first = matches[0];
            var hits = matches.GetArrayLength();
            // matched 是真正对上的那几个字：整行可能是「文件编辑查看」，点中心会点到「编辑」。
            var found = first.TryGetProperty("matched", out var matched) && matched.ValueKind == JsonValueKind.String
                ? matched.GetString() ?? string.Empty
                : first.TryGetProperty("text", out var full) ? full.GetString() ?? string.Empty : string.Empty;
            var approximate = first.TryGetProperty("approximate", out var approx)
                              && approx.ValueKind == JsonValueKind.True;

            return (first.GetProperty("x").GetInt32(), first.GetProperty("y").GetInt32(), hits, found,
                approximate, title, foreground, null);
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

    private static (string Text, bool Failed) Send(string caller, string command, object? arguments)
    {
        if (!HostWake.Ensure())
        {
            return ("未能通过控制台或登录任务唤起后台服务，请检查后台常驻设置。", true);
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
