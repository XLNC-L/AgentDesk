using System.Text.Json;

namespace AgentDesk.Core.Contract;

/// <summary>Host 与子会话内 Agent 之间的命令名。传输与 Host IPC 相同：环回 TCP + 令牌 + 行分隔 JSON。</summary>
public static class AgentCommands
{
    /// <summary>Agent 连上后的第一条消息，带 pid / 会话号。</summary>
    public const string Hello = "hello";

    /// <summary>保活探测。</summary>
    public const string Ping = "ping";

    /// <summary>抓一张整屏画面。参数：<c>{"path":"..."}</c>，返回实际写入的路径。</summary>
    public const string Capture = "capture";

    /// <summary>移动鼠标到绝对坐标。参数：<c>{"x":0,"y":0}</c></summary>
    public const string Move = "move";

    /// <summary>点击。参数：<c>{"x":0,"y":0,"button":"left|right|middle","clicks":1}</c></summary>
    public const string Click = "click";

    /// <summary>拖拽。参数：<c>{"fromX":0,"fromY":0,"toX":0,"toY":0,"button":"left","steps":24}</c></summary>
    public const string Drag = "drag";

    /// <summary>读剪贴板文本。无参数。</summary>
    public const string ClipboardGet = "clipboard-get";

    /// <summary>写剪贴板文本。参数：<c>{"text":"..."}</c></summary>
    public const string ClipboardSet = "clipboard-set";

    /// <summary>滚轮：<c>{"x":0,"y":0,"delta":120}</c>。</summary>
    public const string Wheel = "wheel";

    /// <summary>输入文本（走 KEYEVENTF_UNICODE，不受输入法影响）。参数：<c>{"text":"..."}</c></summary>
    public const string Type = "type";

    /// <summary>按组合键。参数：<c>{"keys":"Ctrl+Shift+S"}</c></summary>
    public const string Key = "key";

    /// <summary>枚举顶层窗口。返回 title / class / pid / rect。</summary>
    public const string Windows = "windows";

    /// <summary>枚举 UIA 控件树。参数：<c>{"depth":5,"max":200,"window":"标题片段"}</c>。</summary>
    public const string Uia = "uia";

    /// <summary>在子会话里启动一个程序。参数：<c>{"path":"notepad.exe","arguments":""}</c></summary>
    public const string Shell = "shell";

    /// <summary>按控件点击（UIA invoke/toggle/select，退回坐标）。参数：<c>{"name":"保存","automationId":"","window":"","type":"","index":0,"action":"auto"}</c></summary>
    public const string UiaClick = "uia-click";

    /// <summary>等控件出现/消失。参数：<c>{"name":"保存","automationId":"","window":"","timeoutMs":8000,"intervalMs":200,"disappear":false}</c></summary>
    public const string WaitUia = "wait-uia";

    /// <summary>截图并在图上给可操作控件编号。参数：<c>{"path":"...","maxWidth":1280,"window":"","limit":24}</c></summary>
    public const string CaptureAnnotated = "capture-annotated";
    public const string Ocr = "ocr";

    /// <summary>管窗口。参数：<c>{"title":"记事本","action":"activate|maximize|minimize|restore|close|move","x":0,"y":0,"width":0,"height":0}</c></summary>
    public const string Window = "window";

    /// <summary>保持唤醒。参数：<c>{"enabled":true,"seconds":0}</c>，seconds=0 表示一直保持。</summary>
    public const string KeepAwake = "keep-awake";

    /// <summary>列子会话进程。参数：<c>{"name":"chrome"}</c>。返回 pid / 名字 / 会话号 / 窗口标题 / 内存。</summary>
    public const string Ps = "ps";

    /// <summary>结束子会话进程。参数：<c>{"pid":1234}</c> 或 <c>{"name":"chrome","all":false}</c>。</summary>
    public const string Kill = "kill";

    /// <summary>
    /// 往控件里写值。参数：<c>{"name":"用户名","value":"admin","range":42,"toggle":"on","expand":"expand","scrollIntoView":true}</c>。
    /// 写完回读校验。
    /// </summary>
    public const string UiaSet = "uia-set";

    /// <summary>起后台作业。参数：<c>{"path":"cmd.exe","args":"/c dir","timeout":60}</c>。立刻返回作业号。</summary>
    public const string JobRun = "job-run";

    /// <summary>列作业。</summary>
    public const string JobList = "job-list";

    /// <summary>取作业输出的一段。参数：<c>{"id":1,"offset":0,"tail":8000}</c>。</summary>
    public const string JobOutput = "job-output";

    /// <summary>取消作业。参数：<c>{"id":1}</c>。</summary>
    public const string JobCancel = "job-cancel";

    /// <summary>
    /// 读/改子会话显示模式。参数：<c>{"width":1280,"height":720,"bits":32,"hz":60,"reset":false}</c>；
    /// 不带参数就是读当前值。
    /// </summary>
    public const string Display = "display";

    /// <summary>
    /// 「agent 鼠标」指示圈的大小与开关：<c>{"size":80,"enabled":true}</c>，两项都可省。
    /// 只管画给人看，不影响点击本身。
    /// </summary>
    public const string Pointer = "pointer";
}

/// <summary>Agent 通道端点（端口 + 令牌），写入 <c>%LOCALAPPDATA%\AgentDesk\agent.endpoint</c>。</summary>
public static class AgentEndpointStore
{
    public static string FilePath => EndpointStore.FilePathFor("agent.endpoint");

    public static void Save(IpcEndpoint endpoint) => EndpointStore.Save(FilePath, endpoint);

    public static IpcEndpoint? Load() => EndpointStore.Load(FilePath);

    public static void Delete() => EndpointStore.Delete(FilePath);
}

/// <summary>Agent 通道状态。</summary>
public sealed record AgentStatusDto(
    bool Connected,
    int Pid,
    int Session,
    string? Error)
{
    public static AgentStatusDto Offline(string? error = null) => new(false, 0, 0, error);
}

internal static class EndpointStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string FilePathFor(string fileName) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk",
        fileName);

    public static void Save(string filePath, IpcEndpoint endpoint)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, JsonSerializer.Serialize(endpoint, Json));
    }

    public static IpcEndpoint? Load(string filePath)
    {
        try
        {
            return File.Exists(filePath)
                ? JsonSerializer.Deserialize<IpcEndpoint>(File.ReadAllText(filePath), Json)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void Delete(string filePath)
    {
        try
        {
            File.Delete(filePath);
        }
        catch (Exception)
        {
            // 删除失败无副作用。
        }
    }
}
