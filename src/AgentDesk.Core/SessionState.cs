namespace AgentDesk.Core;

/// <summary>
/// 子会话生命周期的状态。任何时刻只有一个状态成立。
/// </summary>
public enum SessionState
{
    /// <summary>尚未开始，或已完全清理。</summary>
    Idle = 0,

    /// <summary>正在打开 WTSEnableChildSessions（幂等）。</summary>
    Enabling = 1,

    /// <summary>RDP 控件已发起 ConnectToChildSession。</summary>
    Connecting = 2,

    /// <summary>已连上，正在等待系统注册子会话（此阶段 WTSGetChildSessionId 可能失败）。</summary>
    WaitingForSession = 3,

    /// <summary>子会话 id 有效，但登录尚未完成。</summary>
    Ready = 4,

    /// <summary>已下发计划任务，正在等待目标进程出现。</summary>
    Launching = 5,

    /// <summary>目标进程已在子会话内确认运行。</summary>
    Running = 6,

    /// <summary>已注销，会话 id 失效。</summary>
    LoggedOff = 7,

    /// <summary>任一步失败，<c>LastError</c> 保留原因。</summary>
    Failed = 8,

    /// <summary>已请求注销，暂停抓帧、按需启动和 Agent 补拉。</summary>
    LoggingOff = 9,
}
