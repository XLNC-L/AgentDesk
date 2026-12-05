using System.Linq;
using AgentDesk.Core.Contract;
using Xunit;

namespace AgentDesk.Tests;

/// <summary>
/// 画面指纹判定：这份逻辑决定"过程帧什么时候留、wait --stable 什么时候成立"，
/// 之前用平均灰度差单判据，被任务栏时钟一路刷；改成占比 + 平均差双判后，
/// 这里把两种典型画面固定下来，防止以后调阈值又调回去。
/// </summary>
public class FingerprintTests
{
    private const int Columns = 64;
    private const int Rows = 36;

    private static byte[] Flat(byte value = 60) => Enumerable.Repeat(value, Columns * Rows).ToArray();

    [Fact]
    public void 同一张图算没变()
    {
        var left = Flat();
        var right = Flat();

        Assert.True(Fingerprint.Same(left, right));
    }

    [Fact]
    public void 任务栏时钟跳一格不算变()
    {
        var before = Flat();
        var after = Flat();

        // 右下角 6 个格子（时钟数字大小），灰度从 60 跳到 220
        for (var row = Rows - 1; row > Rows - 3; row--)
        {
            for (var column = Columns - 4; column < Columns - 1; column++)
            {
                after[row * Columns + column] = 220;
            }
        }

        Assert.True(Fingerprint.Same(before, after));
    }

    [Fact]
    public void 窗口平移一整列算变了()
    {
        var before = Flat();
        var after = Flat();

        // 窗口边缘挪动一个格子：一整列 36 个格子翻色
        for (var row = 0; row < Rows; row++)
        {
            after[row * Columns + 20] = 220;
        }

        Assert.False(Fingerprint.Same(before, after));
    }

    [Fact]
    public void 半边重画算变了()
    {
        var before = Flat();
        var after = Flat();

        for (var i = 0; i < before.Length / 2; i++)
        {
            after[i] = 200;
        }

        Assert.False(Fingerprint.Same(before, after));
    }

    [Fact]
    public void 长度对不上或者空一律算变了()
    {
        Assert.False(Fingerprint.Same(null, Flat()));
        Assert.False(Fingerprint.Same(Flat(), null));
        Assert.False(Fingerprint.Same(System.Array.Empty<byte>(), Flat()));
        Assert.False(Fingerprint.Same(Flat(), new byte[10]));
    }

    [Fact]
    public void 差异数值能给出占比和平均差()
    {
        var before = Flat();
        var after = Flat();
        for (var i = 0; i < 100; i++)
        {
            after[i] = 140;
        }

        var diff = Fingerprint.Compare(before, after);

        Assert.InRange(diff.Ratio, 0.04, 0.05);      // 100 / 2304 ≈ 4.3%
        Assert.InRange(diff.Mean, 3.0, 3.6);        // 100 × 80 / 2304 ≈ 3.47
    }
}
