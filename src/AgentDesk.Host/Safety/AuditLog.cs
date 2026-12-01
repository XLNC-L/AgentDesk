using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentDesk.Host.Safety;

/// <summary>
/// 动作审计：凡是"agent 对子会话做了什么"都落一行 JSON，事后能查谁在什么时候点了哪里。
/// <para>
/// 只记动作类命令。移动鼠标、滚动每秒几十条，记了只会把磁盘 IO 变成瓶颈，
/// 而且它们本身不改状态（真要看轨迹，用 diff 比）。
/// </para>
/// </summary>
internal sealed class AuditLog
{
    private const long MaxBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Action<string> _log;

    public AuditLog(string path, Action<string> log)
    {
        _path = path;
        _log = log;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    public string FilePath => _path;

    public void Write(string? caller, string command, string? arguments, bool ok, string? message, long elapsedMs)
    {
        var line = JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.Now.ToString("O"),
            caller = caller ?? "匿名调用方",
            command,
            arguments = Clip(arguments, 300),
            ok,
            message = Clip(message, 300),
            elapsedMs,
        }, Json);

        lock (_gate)
        {
            try
            {
                Roll();
                File.AppendAllText(_path, line + "\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                // 审计写不进去不能挡住正常操作，但要在 host.log 里留痕。
                _log("写审计日志失败：" + ex.Message);
            }
        }
    }

    /// <summary>返回最近 <paramref name="tail"/> 行（新的在后）。</summary>
    public IReadOnlyList<string> Tail(int tail)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path))
                {
                    return Array.Empty<string>();
                }

                var lines = File.ReadAllLines(_path);
                var take = Math.Clamp(tail, 1, 2000);
                return lines.Length <= take ? lines : lines[^take..];
            }
            catch (Exception ex)
            {
                _log("读审计日志失败：" + ex.Message);
                return Array.Empty<string>();
            }
        }
    }

    private void Roll()
    {
        var info = new FileInfo(_path);
        if (!info.Exists || info.Length < MaxBytes)
        {
            return;
        }

        var backup = _path + ".1";
        if (File.Exists(backup))
        {
            File.Delete(backup);
        }

        File.Move(_path, backup);
    }

    private static string? Clip(string? value, int max)
    {
        if (value is null)
        {
            return null;
        }

        // 一行一条：shell 的输出是多行的，直接塞进去会把 jsonl 撑成"半个日志"，Tail 也没法按行切。
        var flat = value.Replace("\r\n", " ⏎ ").Replace('\r', ' ').Replace('\n', ' ');
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
