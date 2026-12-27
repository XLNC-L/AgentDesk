using AgentDesk.Core.Contract;
using AgentDesk.Session;
using AgentDesk.Session.Interop;
using Xunit;

namespace AgentDesk.Tests;

public class SessionLifecycleTests
{
    private static StatusDto Running(int id = 8) =>
        new("Running", id, true, false, false, null, AgentActive: true);

    [Fact]
    public void PreviewFollowsAgentAndRespectsDismissal()
    {
        var policy = new PreviewPolicy();
        Assert.Equal(PreviewAction.Keep, policy.Update(Running() with { AgentActive = false }, true, false));
        Assert.Equal(PreviewAction.Keep, policy.Update(Running(), false, false));
        Assert.Equal(PreviewAction.Show, policy.Update(Running(), true, false));
        policy.Dismiss(8);
        Assert.Equal(PreviewAction.Keep, policy.Update(Running(), true, false));
        Assert.Equal(PreviewAction.Keep, policy.Update(null, true, false));
        Assert.Equal(PreviewAction.Keep, policy.Update(Running(), true, false));
        Assert.Equal(PreviewAction.Close, policy.Update(Running(0) with { State = "LoggedOff" }, true, true));
        Assert.Equal(PreviewAction.Show, policy.Update(Running(), true, false));
        Assert.Equal(PreviewAction.Keep, policy.Update(Running(9), true, true));
        Assert.Equal(PreviewAction.Keep, policy.Update(Running(9), true, false));
        Assert.Equal(PreviewAction.Show, policy.Update(Running(10), true, false));
    }

    [Theory]
    [InlineData("LoggingOff", 8)]
    [InlineData("Idle", 8)]
    [InlineData("Idle", 0)]
    [InlineData("Failed", 8)]
    [InlineData("Running", 8)]
    public void PreviewStaysOpenUntilConfirmedLogoff(string state, int id)
    {
        var policy = new PreviewPolicy();
        var status = Running(id) with { State = state, AgentActive = false, Paused = true };
        Assert.Equal(PreviewAction.Keep, policy.Update(status, true, true));
        Assert.Equal(PreviewAction.Keep, policy.Update(null, true, true));
        // 即使关闭了自动显示，手动打开的小窗也应在注销后关闭。
        Assert.Equal(PreviewAction.Close, policy.Update(Running(0) with { State = "LoggedOff" }, false, true));
        Assert.Equal(PreviewAction.Show, policy.Update(Running(), true, false));
    }

    [Theory]
    [InlineData(null, 1, "warning", true)]
    [InlineData(1, 0, "blocked", false)]
    [InlineData(1, 1, "blocked", false)]
    [InlineData(0, 1, "ok", false)]
    [InlineData(null, null, "ok", false)]
    [InlineData(null, 0, "ok", false)]
    public void SingleSessionHonorsPolicy(int? policy, int? local, string level, bool fix)
    {
        var result = EnvironmentProbe.SessionLimit((uint?)policy, (uint?)local);
        Assert.Equal(level, result.Level);
        Assert.Equal(fix, result.Fixable);
    }

    [Theory]
    [InlineData(0, 0, "AgentDesk.Agent", false)]
    [InlineData(1, 1, "AgentDesk.Agent", false)]
    [InlineData(2, 3, "explorer", false)]
    [InlineData(2, 2, "BetterGenshinImpact", false)]
    [InlineData(2, 2, "explorer", true)]
    [InlineData(2, 0, "AgentDesk.Agent", true)]
    public void RecoverOnlyOwnSession(int os, int marker, string name, bool expected) =>
        Assert.Equal(expected, ResidualSessionPolicy.CanRecover((uint)os, 1, (uint)marker, [name]));

    [Fact]
    public void ExistingWindowsSessionIsNotGone()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Assert.False(ChildSessionApi.ConfirmedGone((uint)process.SessionId));
        Assert.True(ChildSessionApi.ConfirmedGone(123456789));
    }

    [Fact]
    public void TrayRecoverySurvivesHostRestart()
    {
        var file = Path.GetTempFileName();
        try
        {
            const uint child = 123456;
            var launched = new List<string>();
            var first = new TrayAppRecovery((id, name) => name == "EarTrumpet", launched.Add, file);
            first.RememberMainDesktop();
            first.Bind(child, false, _ => { });
            var after = new TrayAppRecovery((_, _) => false, launched.Add, file);
            after.RememberMainDesktop();
            after.Bind(child, true, _ => { });
            after.Restore(_ => { });
            Assert.EndsWith("!EarTrumpet", Assert.Single(launched));
            Assert.False(File.Exists(file));
        }
        finally { File.Delete(file); }
    }
}
