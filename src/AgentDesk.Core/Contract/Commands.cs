namespace AgentDesk.Core.Contract;

/// <summary>IPC 命令名。请求与响应均为单行 JSON。</summary>
public static class Commands
{
    /// <summary>查询 Host 与会话状态。</summary>
    public const string Status = "status";

    /// <summary>创建并启动子会话。</summary>
    public const string Start = "start";

    /// <summary>抓一张当前画面，返回 PNG 的文件路径。</summary>
    public const string Snapshot = "snapshot";

    /// <summary>屏蔽/放开本机鼠标键盘进入子会话。参数：<c>{"blocked":true}</c></summary>
    public const string SetInputBlock = "setInputBlock";

    /// <summary>注销子会话并清理临时计划任务。</summary>
    public const string Logoff = "logoff";

    /// <summary>让 Host 退出（会先注销会话）。</summary>
    public const string Shutdown = "shutdown";
}

/// <summary>状态快照。</summary>
public sealed record StatusDto(
    string State,
    int ChildSessionId,
    bool ChildSessionsEnabled,
    bool InputBlocked,
    string? LastError);

/// <summary>一次性响应。</summary>
public sealed record ResponseDto(bool Ok, string? Message);
