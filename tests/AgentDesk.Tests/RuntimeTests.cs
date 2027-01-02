using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AgentDesk.Agent;
using AgentDesk.Core.Contract;
using Xunit;

namespace AgentDesk.Tests;

public class RuntimeTests
{
    [Fact]
    public async Task ShutdownWaitsForMutexEvenAfterEndpointDisappears()
    {
        var name = "AgentDesk.Tests." + Guid.NewGuid();
        using (var gate = new Mutex(false, name))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => HostLifetime.WaitForExitAsync(name, 100));
        }
        await HostLifetime.WaitForExitAsync(name, 1000);
    }

    [Fact]
    public async Task PartialReplyCannotExtendDeadline()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new IpcEndpoint(((IPEndPoint)listener.LocalEndpoint).Port, "test");
        var ipc = new IpcClient { DeadlineUtc = DateTime.UtcNow.AddMilliseconds(750) };
        var pending = ipc.ExchangeAsync(endpoint, Commands.Status, null);
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await peer.GetStream().WriteAsync("{"u8.ToArray());
        await Assert.ThrowsAsync<TimeoutException>(() => pending);
        await Assert.ThrowsAsync<TimeoutException>(() => ipc.ExchangeAsync(endpoint, Commands.Status, null));
    }

    [Fact]
    public void WindowErrorIsNotAClosedWindow()
    {
        Assert.Throws<InvalidDataException>(() => WaitProbe.ContainsWindow("""{"ok":false}""", "window"));
        Assert.True(WaitProbe.ContainsWindow("""{"data":[{"title":"My Window"}]}""", "window"));
        Assert.False(WaitProbe.ContainsWindow("""{"data":[]}""", "window"));
    }

    [Fact]
    public void OcrRetainsMatchedWordAndForeground()
    {
        using var doc = JsonDocument.Parse("""
            {"data":{"window":{"title":"测试","foreground":false},
                "matches":[{"text":"文件编辑","matched":"编辑","x":12,"y":15},{"x":3,"y":4}]}}
            """);
        Assert.True(OcrResult.TryReadFirstMatch(doc.RootElement, out var x, out var y, out var word,
            out var line, out _, out var title, out var foreground, out var count));
        Assert.Equal((12, 15, "编辑", "文件编辑", "测试", false, 2), (x, y, word, line, title, foreground, count));
    }

    [Fact]
    public void FingerprintComesFromRawCaptureResponse()
    {
        Assert.Equal(new byte[] { 1, 2, 3 }, WaitProbe.FingerprintOf("""{"data":{"fingerprint":"AQID"}}"""));
        Assert.Null(WaitProbe.FingerprintOf("""{"data":{"fingerprint":null}}"""));
    }

    [Fact]
    public void PreviewDoesNotReadFilesOrReuseFailedFrames()
    {
        var bytes = new byte[] { 255, 216, 255, 217 };
        var raw = JsonSerializer.Serialize(new { ok = true, data = new { preview = bytes } });
        Assert.Equal(bytes, PreviewFrame.Decode(raw));
        Assert.Throws<InvalidDataException>(() => PreviewFrame.Decode("""{"ok":true,"data":{"path":"old.jpg"}}"""));
        Assert.Throws<InvalidDataException>(() => PreviewFrame.Decode("""{"ok":false,"data":{"preview":"AQI="}}"""));
    }

    [Fact]
    public void StabilityRequiresTwoComparisonsAndResetsOnChange()
    {
        using var screen = new StableScreen();
        Assert.False(screen.Compare([1], true));
        Assert.False(screen.Compare([1], true));
        Assert.False(screen.Compare([2], true));
        Assert.False(screen.Compare([2], true));
        Assert.True(screen.Compare([2], true));
        Assert.Throws<InvalidDataException>(() => WaitProbe.FingerprintOf("""{"ok":false}"""));
    }

    [Theory]
    [InlineData(144, 96, false, 1440)]
    [InlineData(96, 144, false, 960)]
    [InlineData(144, 144, true, 960)]
    [InlineData(96, 0, true, 1440)]
    public void MixedDpiUsesMonitorScale(uint window, uint monitor, bool match, int expected)
    {
        Assert.Equal(match, Desktop.DpiPolicy.Matches(window, monitor));
        Assert.Equal(expected, 1440 * Desktop.DpiPolicy.ToDipScale(monitor));
    }

    private static int Start(string args, int seconds = 0)
    {
        var job = AgentOps.JobRun("cmd.exe", "/d /c " + args, seconds);
        Assert.True(job.Ok, job.Message);
        return JsonSerializer.SerializeToElement(job.Data).GetProperty("id").GetInt32();
    }

    private static async Task<JsonElement> Finished(int id)
    {
        for (var i = 0; i < 400; i++)
        {
            var result = AgentOps.JobOutput(id, 0, 100);
            Assert.True(result.Ok, result.Message);
            var data = JsonSerializer.SerializeToElement(result.Data);
            if (data.GetProperty("status").GetString() != "running") return data;
            await Task.Delay(25);
        }
        throw new TimeoutException("作业未结束");
    }

    [Fact]
    public async Task JobDrainsBothStreamsAndEvictsHistory()
    {
        var first = Start("echo first & echo last 1>&2");
        var data = await Finished(first);
        var output = data.GetProperty("text").GetString();
        Assert.Contains("first", output);
        Assert.Contains("[err] last", output);
        for (var i = 0; i < 32; i++) await Finished(Start("echo done"));
        Assert.False(AgentOps.JobOutput(first, 0, 100).Ok);
    }

    [Theory]
    [InlineData(0, "cancelled")]
    [InlineData(1, "timeout")]
    public async Task JobStopsOnlyAfterExit(int seconds, string expected)
    {
        var id = Start("ping -n 7 127.0.0.1 >nul", seconds);
        if (seconds == 0) Assert.True(AgentOps.JobCancel(id).Ok);
        var data = await Finished(id);
        Assert.Equal(expected, data.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Number, data.GetProperty("exitCode").ValueKind);
        Assert.False(AgentOps.JobCancel(id).Ok);
    }

    [Fact]
    public async Task OutputCapAppliesToOneLongLine()
    {
        var result = AgentOps.JobRun("powershell.exe",
            "-NoProfile -NonInteractive -Command \"[Console]::Write(('a' * 1100000))\"", 8);
        Assert.True(result.Ok, result.Message);
        var data = await Finished(JsonSerializer.SerializeToElement(result.Data).GetProperty("id").GetInt32());
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.Equal(1048576, data.GetProperty("total").GetInt32());
    }
}
