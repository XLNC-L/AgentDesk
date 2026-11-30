using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;
using AgentDesk.Session;
using AgentDesk.Session.Interop;

namespace AgentDesk.Host.Ipc;

/// <summary>
/// 命令通道：环回 TCP + 一次性令牌。
/// <para>
/// 不用命名管道的原因见 <see cref="IpcEndpointStore"/>：提权进程创建的管道，
/// 普通权限客户端会被完整性级别策略挡住。
/// </para>
/// </summary>
internal sealed class IpcServer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly SessionController _controller;
    private readonly Action<string> _log;
    private readonly Action _shutdown;
    private readonly string _shotDirectory;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private string _token = string.Empty;
    private Task? _loop;

    public IpcServer(SessionController controller, Action<string> log, Action shutdown, string shotDirectory)
    {
        _controller = controller;
        _log = log;
        _shutdown = shutdown;
        _shotDirectory = shotDirectory;
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();

        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        IpcEndpointStore.Save(new IpcEndpoint(port, _token));
        _log($"IPC 已监听 127.0.0.1:{port}，端点信息写入 {IpcEndpointStore.FilePath}");

        _loop = Task.Run(() => LoopAsync(_cts.Token));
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

        IpcEndpointStore.Delete();
    }

    private async Task LoopAsync(CancellationToken token)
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
                _log("IPC 接受连接失败：" + ex.Message);
                continue;
            }

            _ = Task.Run(() => HandleAsync(client), token);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 3000;
                var stream = client.GetStream();

                using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                string response;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var token = document.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
                    if (!IsTokenValid(token))
                    {
                        response = JsonSerializer.Serialize(new ResponseDto(false, "令牌无效"), JsonOptions);
                    }
                    else
                    {
                        var command = document.RootElement.GetProperty("command").GetString() ?? string.Empty;
                        var arguments = document.RootElement.TryGetProperty("arguments", out var args) ? args : default;
                        response = Dispatch(command, arguments);
                    }
                }
                catch (Exception ex)
                {
                    response = JsonSerializer.Serialize(new ResponseDto(false, ex.Message), JsonOptions);
                }

                var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync(response).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log("IPC 会话异常：" + ex.Message);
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

    private string Dispatch(string command, JsonElement arguments)
    {
        _log("IPC 命令：" + command);

        switch (command)
        {
            case Commands.Status:
                var status = new StatusDto(
                    _controller.State.ToString(),
                    (int)_controller.ChildSessionId,
                    ChildSessionApi.IsEnabled(out var enabled) && enabled,
                    _controller.InputBlocked,
                    _controller.LastError);
                return JsonSerializer.Serialize(status, JsonOptions);

            case Commands.SetInputBlock:
                var blocked = arguments.ValueKind == JsonValueKind.Object
                              && arguments.TryGetProperty("blocked", out var value)
                              && value.ValueKind == JsonValueKind.True;
                var applied = _controller.SetInputBlocked(blocked);
                return JsonSerializer.Serialize(
                    new ResponseDto(applied, applied ? null : "输入状态未改变（会话未就绪或提权不足）"),
                    JsonOptions);

            case Commands.Snapshot:
                var path = _controller.Snapshot(_shotDirectory);
                return JsonSerializer.Serialize(new ResponseDto(path is not null, path), JsonOptions);

            case Commands.Logoff:
                _controller.Logoff();
                return JsonSerializer.Serialize(new ResponseDto(true, "已注销"), JsonOptions);

            case Commands.Shutdown:
                _shutdown();
                return JsonSerializer.Serialize(new ResponseDto(true, "正在退出"), JsonOptions);

            case Commands.Start:
                return JsonSerializer.Serialize(new ResponseDto(false, "P0 阶段会话在 Host 启动时自动创建"), JsonOptions);

            default:
                return JsonSerializer.Serialize(new ResponseDto(false, "未知命令：" + command), JsonOptions);
        }
    }
}
