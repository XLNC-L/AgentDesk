using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Host.Agent;

/// <summary>
/// Agent 收到命令但在超时内一个字都没回。
/// <para>
/// 和"连接断了"分开：断了是会话没了，超时是 Agent 自己卡住（典型是 UIA 在某个窗口上死等）。
/// 这种情况必须把连接丢掉——响应可能迟到，留着会把下一条命令的回复读串。
/// </para>
/// </summary>
public sealed class AgentTimeoutException : Exception
{
    public AgentTimeoutException(string command, int timeoutMs, int agentPid)
        : base($"Agent 执行「{command}」超过 {timeoutMs / 1000.0:0.#} 秒没有回应。")
    {
        Command = command;
        TimeoutMs = timeoutMs;
        AgentPid = agentPid;
    }

    public string Command { get; }

    public int TimeoutMs { get; }

    /// <summary>卡住的那个 Agent 进程，调用方可以用它来清理。</summary>
    public int AgentPid { get; }
}

/// <summary>
/// 与子会话内 Agent 的长连接通道。
/// <para>
/// 方向是 Agent 反向连 Host：子会话和主会话共享回环网络，这样 Host 不需要跨会话找进程，
/// 也不需要额外的防火墙规则。
/// </para>
/// </summary>
internal sealed class AgentChannel
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private TcpClient? _agent;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private string _token = string.Empty;
    private int _agentPid;
    private int _agentSession;
    private Task? _loop;

    public AgentChannel(Action<string> log)
    {
        _log = log;
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();

        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        AgentEndpointStore.Save(new IpcEndpoint(port, _token));
        _log($"Agent 通道已监听 127.0.0.1:{port}，端点写入 {AgentEndpointStore.FilePath}");

        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch (Exception)
        {
            // 已停止。
        }

        lock (_gate)
        {
            DisposeAgent();
        }

        AgentEndpointStore.Delete();
    }

    public AgentStatusDto Status()
    {
        lock (_gate)
        {
            return _agent is null
                ? AgentStatusDto.Offline("Agent 尚未连入")
                : new AgentStatusDto(true, _agentPid, _agentSession, null);
        }
    }

    /// <summary>向 Agent 下发命令，返回原始响应行。失败抛异常，由调用方转成错误响应。</summary>
    public string Send(string command, object? arguments, int timeoutMs = 8000)
    {
        lock (_gate)
        {
            if (_agent is null || _reader is null || _writer is null)
            {
                throw new InvalidOperationException(
                    "子会话还没就绪，Agent 没连进来。先 agentdesk-cli start 建会话，"
                    + "再用 agentdesk-cli status 确认状态是「Agent 运行中」。");
            }

            _agent.ReceiveTimeout = timeoutMs;
            var request = JsonSerializer.Serialize(new { command, arguments }, Json);

            try
            {
                _writer.WriteLine(request);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // 写失败说明链路已断（多半是子会话被注销），别再对外宣称"已连入"。
                DisposeAgent();
                throw new InvalidOperationException(
                    "Agent 连接已断开（子会话可能已注销）。agentdesk-cli status 看当前状态，"
                    + "需要的话 agentdesk-cli start 重开一个。", ex);
            }

            string? line;
            try
            {
                line = _reader.ReadLine();
            }
            catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut }
                                          || ex.InnerException is SocketException { SocketErrorCode: SocketError.WouldBlock })
            {
                // 超时：这条流已经不可信（回复可能迟到，读下去会错位），直接丢掉。
                var stuckPid = _agentPid;
                DisposeAgent();
                throw new AgentTimeoutException(command, timeoutMs, stuckPid);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                DisposeAgent();
                throw new InvalidOperationException(
                    "Agent 连接已断开。agentdesk-cli status 看当前状态，需要的话 agentdesk-cli start 重开一个。", ex);
            }

            if (line is null)
            {
                DisposeAgent();
                throw new InvalidOperationException(
                    "Agent 连接已断开。agentdesk-cli status 看当前状态，需要的话 agentdesk-cli start 重开一个。");
            }

            return line;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is not null)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log("Agent 通道接受连接失败：" + ex.Message);
                continue;
            }

            _ = Task.Run(() => Handshake(client), token);
        }
    }

    private void Handshake(TcpClient client)
    {
        try
        {
            client.ReceiveTimeout = 5000;
            var stream = client.GetStream();
            var reader = new StreamReader(stream, new UTF8Encoding(false));
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

            var line = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(line))
            {
                client.Dispose();
                return;
            }

            using var document = JsonDocument.Parse(line);
            var helloToken = document.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
            if (!IsTokenValid(helloToken))
            {
                _log("Agent 握手令牌无效，连接被拒绝");
                client.Dispose();
                return;
            }

            var arguments = document.RootElement.TryGetProperty("arguments", out var a) ? a : default;
            var pid = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("pid", out var p) ? p.GetInt32() : 0;
            var session = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("session", out var s) ? s.GetInt32() : 0;

            lock (_gate)
            {
                DisposeAgent();
                _agent = client;
                _reader = reader;
                _writer = writer;
                _agentPid = pid;
                _agentSession = session;
            }

            _log($"Agent 已连入：pid={pid} session={session}");
        }
        catch (Exception ex)
        {
            _log("Agent 握手失败：" + ex.Message);
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // 忽略。
            }
        }
    }

    private bool IsTokenValid(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(_token))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(candidate),
            Encoding.UTF8.GetBytes(_token));
    }

    private void DisposeAgent()
    {
        try
        {
            _writer?.Dispose();
            _reader?.Dispose();
            _agent?.Dispose();
        }
        catch (Exception)
        {
            // 忽略关闭异常。
        }

        _writer = null;
        _reader = null;
        _agent = null;
        _agentPid = 0;
        _agentSession = 0;
    }
}
