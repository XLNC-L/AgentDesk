namespace AgentDesk.Core.Contract;

/// <summary>
/// 画面指纹比较：64×36 灰度缩略图（2304 个格子、底部任务栏已挖掉）之间判"画面到底变没变"。
/// <para>
/// 只用平均灰度差不行：任务栏时钟每秒跳一下，十来个格子差上百级灰度，平均下来 1.3 左右，
/// 静止画面被当成一直在动（<c>wait --stable</c> 要等十几秒、过程帧被时钟刷）。
/// 只用"变化格子占比"也不行：窗口平移时每帧只多露出几条窄边，占比常年 0.7%，
/// 慢慢拖开整个窗口反而一帧都不存。
/// </para>
/// <para>
/// 两个都看：占比管"成片变色"，平均差管"细长条带慢慢挪"。任务栏已经抠掉，噪声很低，
/// 平均差阈值可以压到 0.2（实测静止画面 &lt; 0.1）。
/// </para>
/// </summary>
public static class Fingerprint
{
    /// <summary>单个格子灰度差超过这个数才算"这一格变了"，抗 JPEG 压缩噪声。</summary>
    public const int PixelDelta = 12;

    /// <summary>变了的格子占比超过这个比例，算画面成片变了。</summary>
    public const double ChangeRatio = 0.02;

    /// <summary>
    /// 平均灰度差超过这个数，算画面变了（抓窗口平移那种细长变化）。
    /// 定 0.5 是留了余量：万一任务栏没被裁掉，时钟跳一格约 0.42，仍不刷帧；
    /// 而窗口边缘挪一个格子是 2.5 上下，照样抓得住。
    /// </summary>
    public const double MeanDelta = 0.5;

    /// <summary>两张指纹差多少。</summary>
    public readonly record struct Difference(double Ratio, double Mean);

    /// <summary>两张指纹的差异；长度对不上（含空）返回"整幅都变了"。</summary>
    public static Difference Compare(byte[]? previous, byte[]? current)
    {
        if (previous is null || current is null || previous.Length == 0 || previous.Length != current.Length)
        {
            return new Difference(1.0, 255);
        }

        long sum = 0;
        var changed = 0;
        for (var i = 0; i < previous.Length; i++)
        {
            var delta = Math.Abs(previous[i] - current[i]);
            sum += delta;
            if (delta > PixelDelta)
            {
                changed++;
            }
        }

        return new Difference(changed / (double)previous.Length, sum / (double)previous.Length);
    }

    /// <summary>两张指纹是不是同一幅画面。</summary>
    public static bool Same(byte[]? previous, byte[]? current)
    {
        var diff = Compare(previous, current);
        return diff.Ratio <= ChangeRatio && diff.Mean <= MeanDelta;
    }
}
