namespace AgentDesk.Core.Contract;

public static class HostLifetime
{
    public const string MutexName = @"Global\AgentDesk.Host.SingleInstance";
    public static async Task WaitForExitAsync(string name, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Mutex.TryOpenExisting(name, out var handle))
        {
            handle.Dispose();
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("后台仍在退出，请稍后重试。");
            await Task.Delay(150).ConfigureAwait(false);
        }
    }
}
