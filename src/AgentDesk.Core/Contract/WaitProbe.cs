using System.Text.Json;

namespace AgentDesk.Core.Contract;

public static class WaitProbe
{
    public static bool WindowPresent(IpcClient ipc, string title) =>
        ContainsWindow(ipc.SendRaw(Commands.AgentWindows), title);

    internal static bool ContainsWindow(string raw, string title)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if ((root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False) ||
            !root.TryGetProperty("data", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("无法确认窗口列表。");
        return list.EnumerateArray().Any(item => item.TryGetProperty("title", out var value)
            && value.GetString()?.Contains(title, StringComparison.OrdinalIgnoreCase) == true);
    }

    public static bool StateIs(IpcClient ipc, string wanted)
    {
        using var doc = JsonDocument.Parse(ipc.SendRaw(Commands.Status));
        return doc.RootElement.TryGetProperty("state", out var state)
            && string.Equals(state.GetString(), wanted, StringComparison.OrdinalIgnoreCase);
    }

    public static byte[]? FingerprintOf(string response)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            if (document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
                throw new InvalidDataException("截图失败，无法判断画面是否稳定。");
            if (!document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("fingerprint", out var print)
                || print.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var encoded = print.GetString();
            return string.IsNullOrWhiteSpace(encoded) ? null : Convert.FromBase64String(encoded);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("截图指纹格式无效。", ex);
        }
    }
}
