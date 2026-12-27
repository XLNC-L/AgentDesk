namespace AgentDesk.Session;

/// <summary>残留子会话的归属判断结果。</summary>
public enum ResidualOwner
{
    /// <summary>没认出来是谁的，按"我们自己的旧会话"处理。</summary>
    Unknown = 0,

    /// <summary>BetterGI 的桌面分身占着这个子会话。</summary>
    BetterGenshinImpact = 1,
}

/// <summary>
/// 残留子会话归属策略：每个用户只有一个子会话，启动前必须处理残留，但残留不一定是我们的，
/// 也可能是别的桌面分身程序（目前已知 BetterGI）。这条策略纯粹是名字匹配，不碰系统 API，
/// 所以可以单独测。
/// </summary>
public static class ResidualSessionPolicy
{
    /// <summary>BetterGI 桌面分身在子会话里跑的主进程名关键字。</summary>
    public const string BetterGenshinImpactMarker = "BetterGenshinImpact";

    /// <summary>按进程名清单判断子会话归属。</summary>
    public static ResidualOwner Detect(IEnumerable<string> processNames)
    {
        ArgumentNullException.ThrowIfNull(processNames);

        foreach (var name in processNames)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (name.Contains(BetterGenshinImpactMarker, StringComparison.OrdinalIgnoreCase))
            {
                return ResidualOwner.BetterGenshinImpact;
            }
        }

        return ResidualOwner.Unknown;
    }

    // 必须是 Windows 当前报告的子会话，同时有 AgentDesk 的归属证据。
    internal static bool CanRecover(uint id, uint main, uint marker, IReadOnlyList<string> names) =>
        id is not (0 or uint.MaxValue) && id != main && Detect(names) == ResidualOwner.Unknown &&
        (marker == id || names.Contains("AgentDesk.Agent", StringComparer.OrdinalIgnoreCase));

    /// <summary>生成给用户看的提示文案。</summary>
    public static string Describe(ResidualOwner owner, uint sessionId)
    {
        return owner switch
        {
            ResidualOwner.BetterGenshinImpact =>
                $"子会话 {sessionId} 属于 BetterGI 桌面分身。每个用户只有一个子会话，" +
                "请先关闭 BetterGI 桌面分身再启动 AgentDesk（AgentDesk 不会替你注销它）。",
            _ => $"子会话 {sessionId} 没有认出归属，按 AgentDesk 自己的旧会话处理。",
        };
    }
}
