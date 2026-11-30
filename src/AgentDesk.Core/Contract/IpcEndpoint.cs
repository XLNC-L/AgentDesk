using System.Text.Json;

namespace AgentDesk.Core.Contract;

/// <summary>Host 监听的环回端点。</summary>
public sealed record IpcEndpoint(int Port, string Token);

/// <summary>
/// 端点信息的落盘位置。
/// <para>
/// 为什么不用命名管道：Host 是提权进程，它创建的命名管道带高完整性标签，
/// 普通权限的 App 连接会被 mandatory policy 拒绝（实测 <c>Access to the path is denied</c>）。
/// 环回 TCP 不受完整性级别限制，配合随机端口 + 令牌即可。
/// </para>
/// </summary>
public static class IpcEndpointStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk",
        "host.endpoint");

    public static void Save(IpcEndpoint endpoint)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(endpoint, Json));
    }

    public static IpcEndpoint? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            return JsonSerializer.Deserialize<IpcEndpoint>(File.ReadAllText(FilePath), Json);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void Delete()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception)
        {
            // 删除失败无副作用，下次启动会覆盖。
        }
    }
}
