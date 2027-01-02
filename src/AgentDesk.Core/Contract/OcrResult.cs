using System.Text.Json;

namespace AgentDesk.Core.Contract;

public static class OcrResult
{
    /// <summary>从 OCR 回执里取第一条命中，顺带把整行原文、目标窗口名、是否在前台一起带出来。</summary>
    public static bool TryReadFirstMatch(JsonElement root, out int x, out int y, out string found, out string shown,
        out bool approximate, out string windowTitle, out bool foreground, out int count)
    {
        count = x = y = 0;
        found = shown = windowTitle = string.Empty;
        approximate = false;
        foreground = true;

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (data.TryGetProperty("window", out var window) && window.ValueKind == JsonValueKind.Object)
        {
            if (window.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
            {
                windowTitle = title.GetString() ?? string.Empty;
            }

            if (window.TryGetProperty("foreground", out var fg)
                && (fg.ValueKind == JsonValueKind.True || fg.ValueKind == JsonValueKind.False))
            {
                foreground = fg.ValueKind == JsonValueKind.True;
            }
        }

        if (!data.TryGetProperty("matches", out var matches)
            || matches.ValueKind != JsonValueKind.Array
            || matches.GetArrayLength() == 0)
        {
            return false;
        }

        count = matches.GetArrayLength();
        var first = matches[0];
        if (first.ValueKind != JsonValueKind.Object ||
            !first.TryGetProperty("x", out var px) || px.ValueKind != JsonValueKind.Number || !px.TryGetInt32(out x) ||
            !first.TryGetProperty("y", out var py) || py.ValueKind != JsonValueKind.Number || !py.TryGetInt32(out y))
        {
            return false;
        }

        shown = first.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
        found = first.TryGetProperty("matched", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? shown
            : shown;
        approximate = first.TryGetProperty("approximate", out var approx) && approx.ValueKind == JsonValueKind.True;
        return true;
    }
}
