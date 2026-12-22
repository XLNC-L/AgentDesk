using AgentDesk.Session;
using Xunit;

namespace AgentDesk.Tests;

public class TrayAppRecoveryTests
{
    [Theory]
    [InlineData("EarTrumpet", true, true, false, true)]
    [InlineData("TranslucentTB", true, true, false, true)]
    [InlineData("EarTrumpet", true, true, true, false)]
    [InlineData("EarTrumpet", false, true, false, false)]
    [InlineData("EarTrumpet", true, false, false, false)]
    public void Restore_OnlyDisplacedApps_Once(string app, bool onMain, bool inChild,
        bool stillOnMain, bool shouldRestore)
    {
        const uint child = 123456;
        var launched = new List<string>();
        var recovery = new TrayAppRecovery(
            (id, name) => name == app && (id == child ? inChild : onMain), launched.Add);

        recovery.RememberMainDesktop();
        recovery.ObserveChild(child);
        // 两个进程短暂重叠，注销前分身进程已经退出。
        onMain = stillOnMain;
        inChild = false;
        recovery.ObserveChild(child);
        recovery.Restore(_ => { });
        recovery.Restore(_ => { });

        if (shouldRestore)
        {
            Assert.EndsWith("!" + app, Assert.Single(launched));
        }
        else
        {
            Assert.Empty(launched);
        }
    }
}
