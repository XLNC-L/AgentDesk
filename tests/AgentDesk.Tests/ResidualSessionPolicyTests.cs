using AgentDesk.Session;
using Xunit;

namespace AgentDesk.Tests;

/// <summary>残留子会话归属策略的单元测试（纯名字匹配，不依赖系统 API）。</summary>
public class ResidualSessionPolicyTests
{
    [Fact]
    public void Detect_RecognizesBetterGiProcess()
    {
        var owner = ResidualSessionPolicy.Detect(new[] { "explorer.exe", "BetterGenshinImpact.exe" });

        Assert.Equal(ResidualOwner.BetterGenshinImpact, owner);
    }

    [Theory]
    [InlineData("bettergenshinimpact.exe")]
    [InlineData("BetterGenshinImpact_Child.exe")]
    [InlineData("BETTERGENSHINIMPACT")]
    public void Detect_IsCaseInsensitiveAndSuffixTolerant(string processName)
    {
        Assert.Equal(ResidualOwner.BetterGenshinImpact, ResidualSessionPolicy.Detect(new[] { processName }));
    }

    [Fact]
    public void Detect_ReturnsUnknownForOrdinaryShellSession()
    {
        var names = new[] { "explorer.exe", "RuntimeBroker.exe", "svchost.exe", "Notepad.exe" };

        Assert.Equal(ResidualOwner.Unknown, ResidualSessionPolicy.Detect(names));
    }

    [Fact]
    public void Detect_ToleratesEmptyAndBlankNames()
    {
        Assert.Equal(ResidualOwner.Unknown, ResidualSessionPolicy.Detect(Array.Empty<string>()));
        Assert.Equal(ResidualOwner.Unknown, ResidualSessionPolicy.Detect(new[] { "", "   " }));
        Assert.Equal(ResidualOwner.BetterGenshinImpact, ResidualSessionPolicy.Detect(new[] { "", "BetterGenshinImpact.exe" }));
    }

    [Fact]
    public void Describe_MentionsSessionIdAndRefusesLogoff_ForForeignSession()
    {
        var text = ResidualSessionPolicy.Describe(ResidualOwner.BetterGenshinImpact, 42);

        Assert.Contains("BetterGI", text);
        Assert.Contains("42", text);
        Assert.Contains("先关闭", text);
    }

    [Fact]
    public void Describe_MarksUnknownSessionAsOurOwn()
    {
        var text = ResidualSessionPolicy.Describe(ResidualOwner.Unknown, 7);

        Assert.Contains("7", text);
        Assert.Contains("旧会话", text);
    }
}
