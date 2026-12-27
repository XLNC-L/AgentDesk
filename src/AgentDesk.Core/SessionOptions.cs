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

    /// <summary>仅在实际建立 RDP 连接时读取，Host 常驻期间不缓存密码。</summary>
    public Func<(string Domain, string UserName, string Password)>? ReadCredential { get; init; }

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
