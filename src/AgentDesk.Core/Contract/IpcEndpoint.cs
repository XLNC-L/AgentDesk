using System.Text.Json;

namespace AgentDesk.Core.Contract;

/// <summary>Host 监听的环回端点。</summary>
public sealed record IpcEndpoint(int Port, string Token);

/// <summary>
/// Host 命令通道的端点文件。
/// <para>
/// 为什么不用命名管道：Host 是提权进程，它创建的命名管道带高完整性标签，
/// 普通权限的 App 连接会被 mandatory policy 拒绝（实测 <c>Access to the path is denied</c>）。
/// 环回 TCP 不受完整性级别限制，配合随机端口 + 令牌即可。
/// </para>
/// </summary>
public static class IpcEndpointStore
{
    public static string FilePath => EndpointStore.FilePathFor("host.endpoint");

    public static void Save(IpcEndpoint endpoint) => EndpointStore.Save(FilePath, endpoint);

    public static IpcEndpoint? Load() => EndpointStore.Load(FilePath);

    public static void Delete() => EndpointStore.Delete(FilePath);
}
