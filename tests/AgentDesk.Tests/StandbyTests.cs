using AgentDesk.Core.Contract;
using AgentDesk.Session.Viewer;
using Xunit;

namespace AgentDesk.Tests;

public class StandbyTests
{
    [Fact]
    public void ReleaseOncePerSustainedIdlePeriod()
    {
        var policy = new StandbyMemory();
        Assert.False(policy.ShouldRelease(true, 100));
        Assert.False(policy.ShouldRelease(true, 3000));
        Assert.True(policy.ShouldRelease(true, 3100));
        Assert.False(policy.ShouldRelease(true, 90000));
        Assert.False(policy.ShouldRelease(false, 91000));
        Assert.False(policy.ShouldRelease(true, 92000));
        Assert.False(policy.ShouldRelease(false, 93000));
        Assert.False(policy.ShouldRelease(true, 95000));
        Assert.True(policy.ShouldRelease(true, 98000));
    }

    [Fact]
    public void IdleHostDoesNotLoadViewer()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var window = new RdpHostWindow();
                _ = window.Handle;
                Assert.False(window.IsConnected);
                Assert.Null(window.Snapshot());
                Assert.False(window.SetInputBlocked(true));
                window.ReleaseViewer();
                Assert.Equal(IntPtr.Zero, window.ControlHandle);
                Assert.Empty(window.Controls);
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(failure);
    }
}
