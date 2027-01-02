using System.Text.Json;

namespace AgentDesk.Core.Contract;

public static class PreviewFrame
{
    public static byte[] Decode(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
            root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("preview", out var frame) && frame.ValueKind == JsonValueKind.String &&
            frame.TryGetBytesFromBase64(out var bytes) && bytes.Length > 0)
            return bytes;
        throw new InvalidDataException(root.TryGetProperty("message", out var message) &&
            message.ValueKind == JsonValueKind.String ? message.GetString() : "后台未返回预览，请确认版本一致。");
    }
}
