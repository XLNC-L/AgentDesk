namespace AgentDesk.Core;

/// <summary>
/// 会话参数。默认值由调用方按主屏分辨率填充。
/// </summary>
public sealed record SessionOptions
{
    /// <summary>子会话桌面宽度。必须等于主屏宽度，见 <see cref="SessionConstraints"/>。</summary>
    public required int DesktopWidth { get; init; }

    /// <summary>子会话桌面高度。必须等于主屏高度。</summary>
    public required int DesktopHeight { get; init; }

    /// <summary>是否保留子会话的桌面外壳（explorer）。默认保留：图标、任务栏可见，便于人工观察。</summary>
    public bool KeepShell { get; init; } = true;

    /// <summary>要在子会话内拉起的程序绝对路径。</summary>
    public string TargetPath { get; init; } = string.Empty;

    /// <summary>目标程序参数。</summary>
    public string TargetArguments { get; init; } = string.Empty;

    /// <summary>
    /// 子会话登录域（通常就是机器名）。留空时用当前进程用户所在的域。
    /// <para>
    /// 这三个凭据字段是给"Host 自己连子会话"那条路准备的：控制台连的时候会预填用户名、
    /// 把密码送进 RDP 控件，所以能自动登录进桌面；Host 早期那条路什么都没填，
    /// 控件就在登录界面干等，20 秒后会话被判成"没有 shell"，再拉 Agent 也拉不进去。
    /// </para>
    /// </summary>
    public string Domain { get; init; } = string.Empty;

    /// <summary>子会话登录用户名。留空时用当前进程用户名。</summary>
    public string UserName { get; init; } = string.Empty;

    /// <summary>子会话登录密码（DPAPI 解出来的明文，只在内存里过一遍）。留空则不主动送，退回弹框。</summary>
    public string Password { get; init; } = string.Empty;

    /// <summary>等待子会话注册的超时。</summary>
    public TimeSpan BindTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>等待会话登录完成（出现 shell）的超时。</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>拉起后回查目标进程的等待时间。</summary>
    public TimeSpan LaunchVerifyDelay { get; init; } = TimeSpan.FromSeconds(4);

    public static SessionOptions ForPrimaryDisplay(int primaryWidth, int primaryHeight) =>
        new()
        {
            DesktopWidth = primaryWidth,
            DesktopHeight = primaryHeight,
        };
}
