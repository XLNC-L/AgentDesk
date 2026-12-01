namespace AgentDesk.Core.Contract;

/// <summary>
/// 给 HTTP 客户端（curl、Python、网页里的 fetch）用的环回端点。
/// <para>
/// 和 IPC 端点分开一份令牌：HTTP 是给外面的 agent 用的，让它拿到 IPC 令牌不合适。
/// </para>
/// </summary>
public sealed record HttpEndpoint(int Port, string Token)
{
    public string BaseUrl => $"http://127.0.0.1:{Port}";
}

public static class HttpEndpointStore
{
    public static string FilePath => EndpointStore.FilePathFor("http.endpoint");

    public static void Save(HttpEndpoint endpoint)
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(endpoint));
    }

    public static HttpEndpoint? Load()
    {
        try
        {
            var path = FilePath;
            return File.Exists(path)
                ? System.Text.Json.JsonSerializer.Deserialize<HttpEndpoint>(File.ReadAllText(path))
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void Delete() => EndpointStore.Delete(FilePath);
}
