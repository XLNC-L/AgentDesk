using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AgentDesk.Core.Contract;

/// <summary>
/// Host 的客户端。传输为环回 TCP，请求/响应各一行 JSON。
/// </summary>
public sealed class IpcClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Host 是否在运行（能连上端点即可）。</summary>
    public static bool IsHostRunning()
    {
        var endpoint = IpcEndpointStore.Load();
        if (endpoint is null)
        {
            return false;
        }

        try
        {
            // 先看本机有没有人在这个端口上 LISTEN。
            // 直接 TcpClient.Connect 到没人监听的环回端口，Windows 上不是立刻 RST，
            // 而是要等一次 SYN 超时——实测两秒。控制台一秒轮询一次，
            // 等于每秒白等两秒，界面自然一顿一顿的。读监听表是微秒级的。
            if (!IsListeningOn(endpoint.Port))
            {
                return false;
            }

            using var probe = new TcpClient();
            probe.Connect(IPAddress.Loopback, endpoint.Port);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsListeningOn(int port)
    {
        try
        {
            foreach (var listener in System.Net.NetworkInformation.IPGlobalProperties
                         .GetIPGlobalProperties().GetActiveTcpListeners())
            {
                if (listener.Port == port && (IPAddress.IsLoopback(listener.Address) || listener.Address.Equals(IPAddress.Any)))
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // 拿不到监听表就当"可能在跑"，退回原来的探测方式，别把能连的说成没跑。
            return true;
        }

        return false;
    }

    /// <summary>
    /// 调用方名字。控制台自己用默认值；外部 agent（Claude Code、Codex 之类）接入时自报家门，
    /// Host 会把它记进状态，控制台顶部就能显示"现在是谁在操作分身"。
    /// </summary>
    public string ClientName { get; init; } = IpcClient.ConsoleClient;

    /// <summary>整个请求的超时，包含连接、发送及读取。</summary>
    public int TimeoutMs { get; init; }
    public DateTime? DeadlineUtc { get; init; }

    public static int RemainingMs(DateTime deadline) =>
        (int)Math.Clamp(Math.Ceiling((deadline - DateTime.UtcNow).TotalMilliseconds), 0, int.MaxValue);

    private int Budget(string command)
    {
        var limit = TimeoutMs > 0 ? TimeoutMs : command switch
        {
            Commands.Status => 5000,
            Commands.Takeover => 15000,
            _ => 240000 // 冷启动和最长 180 秒的 shell 命令
        };
        return DeadlineUtc is { } end ? Math.Min(limit, RemainingMs(end)) : limit;
    }

    /// <summary>控制台的默认客户端名，Host 用它区分"自己在轮询"和"外部 agent 在动手"。</summary>
    public const string ConsoleClient = "AgentDesk 控制台";

    /// <summary>发送命令并读取单行响应。</summary>
    public TResponse Send<TResponse>(string command, object? arguments = null) where TResponse : class
    {
        return JsonSerializer.Deserialize<TResponse>(SendRaw(command, arguments), JsonOptions)
               ?? throw new InvalidOperationException("Host 返回了无法解析的响应。");
    }

    /// <summary>
    /// 发送命令，原样返回那一行 JSON。
    /// <para>命令行工具要把 Host 的响应直接透给调用方（脚本、外部 agent），中间不做类型转换。</para>
    /// </summary>
    public string SendRaw(string command, object? arguments = null)
    {
        var endpoint = IpcEndpointStore.Load()
                       ?? throw new InvalidOperationException("Host 未运行（找不到端点文件 host.endpoint）。");

        return ExchangeAsync(endpoint, command, arguments).GetAwaiter().GetResult();
    }

    public static async Task<StatusDto?> PollStatusAsync()
    {
        if (IpcEndpointStore.Load() is not { } endpoint) return null;
        try
        {
            var raw = await new IpcClient().ExchangeAsync(endpoint, Commands.Status, null).ConfigureAwait(false);
            return JsonSerializer.Deserialize<StatusDto>(raw, JsonOptions);
        }
        catch (SocketException) when (!IsHostRunning())
        {
            return null;
        }
    }

    internal async Task<string> ExchangeAsync(IpcEndpoint endpoint, string command, object? arguments)
    {
        var budget = Budget(command);
        if (budget == 0) throw new TimeoutException("请求期限已过。");
        using var timeout = new CancellationTokenSource(budget);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, timeout.Token).ConfigureAwait(false);
            using var stream = client.GetStream();
            var request = JsonSerializer.Serialize(new
            {
                token = endpoint.Token,
                command,
                arguments,
                client = ClientName,
            }, JsonOptions);

            var payload = Encoding.UTF8.GetBytes(request + "\n");
            await stream.WriteAsync(payload, timeout.Token).ConfigureAwait(false);

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) ?? "{\"ok\":false,\"message\":\"Host 无响应\"}";
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Host 请求 {command} 超过 {budget} 毫秒，执行结果未知。");
        }
    }
}
