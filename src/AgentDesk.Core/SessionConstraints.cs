namespace AgentDesk.Core;

/// <summary>
/// 创建子会话前必须通过的硬约束。违反这些约束会导致主桌面被破坏，而不是"效果差一点"。
/// </summary>
public static class SessionConstraints
{
    /// <summary>
    /// 校验子会话尺寸必须等于主屏分辨率。
    /// <para>
    /// 原因：子会话与主会话属于同一用户，两个 explorer 共用
    /// <c>%LOCALAPPDATA%\Microsoft\Windows\Explorer\iconcache_*.db</c>。
    /// 显示规格不一致时双方互相判定对方缓存过期，形成对刷死循环：实测子会话 explorer
    /// 10 秒消耗 8.5 秒 CPU、缓存每 10 秒重写一次、主桌面图标持续刷新。
    /// </para>
    /// </summary>
    public static void EnsureMatchesPrimary(int width, int height, int primaryWidth, int primaryHeight)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ConstraintViolationException($"子会话尺寸非法：{width}x{height}。");
        }

        if (width == primaryWidth && height == primaryHeight)
        {
            return;
        }

        throw new ConstraintViolationException(
            $"子会话尺寸 {width}x{height} 与主屏 {primaryWidth}x{primaryHeight} 不一致。" +
            "同一用户的两个 explorer 共用一份图标缓存，规格不一致会形成对刷死循环，" +
            "表现为主桌面图标持续刷新、explorer 占满一个核。见 docs/limitations.md 第 1 条。");
    }
}

/// <summary>违反 <see cref="SessionConstraints"/> 时抛出。</summary>
public sealed class ConstraintViolationException : Exception
{
    public ConstraintViolationException(string message) : base(message)
    {
    }
}
