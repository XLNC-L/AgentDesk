using System.Security.Cryptography;

namespace AgentDesk.Core.Contract;

/// <summary>连续两次比较都稳定才返回成功。旧版 Agent 没有指纹时使用文件哈希。</summary>
public sealed class StableScreen : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"agentdesk-wait-{Guid.NewGuid():N}.png");
    private byte[]? _previous;
    private bool _wasHash;
    private int _hits;

    public bool Sample(IpcClient ipc)
    {
        var raw = ipc.SendRaw(Commands.AgentCapture, new { path = _path, maxWidth = 640, fingerprint = true });
        var print = WaitProbe.FingerprintOf(raw);
        return Compare(print ?? SHA256.HashData(File.ReadAllBytes(_path)), print == null);
    }

    internal bool Compare(byte[] current, bool hash)
    {
        var same = _previous != null && hash == _wasHash &&
            (hash ? current.AsSpan().SequenceEqual(_previous) : Fingerprint.Same(_previous, current));
        _previous = current;
        _wasHash = hash;
        _hits = same ? _hits + 1 : 0;
        return _hits >= 2;
    }

    public void Dispose()
    {
        try { File.Delete(_path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
