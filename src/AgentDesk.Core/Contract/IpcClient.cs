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
            using var probe = new TcpClient();
            probe.Connect(IPAddress.Loopback, endpoint.Port);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>发送命令并读取单行响应。</summary>
    public TResponse Send<TResponse>(string command, object? arguments = null) where TResponse : class
    {
        var endpoint = IpcEndpointStore.Load()
                       ?? throw new InvalidOperationException("Host 未运行（找不到端点文件 host.endpoint）。");

        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, endpoint.Port);

        using var stream = client.GetStream();
        var request = JsonSerializer.Serialize(new
        {
            token = endpoint.Token,
            command,
            arguments,
        }, JsonOptions);

        var payload = Encoding.UTF8.GetBytes(request + "\n");
        stream.Write(payload, 0, payload.Length);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var line = reader.ReadLine() ?? "{\"ok\":false,\"message\":\"Host 无响应\"}";
        return JsonSerializer.Deserialize<TResponse>(line, JsonOptions)
               ?? throw new InvalidOperationException("Host 返回了无法解析的响应。");
    }
}
