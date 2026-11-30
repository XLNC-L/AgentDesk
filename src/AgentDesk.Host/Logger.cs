using System.Text;

namespace AgentDesk.Host;

/// <summary>极简文件日志。P0 不引入日志框架。</summary>
internal static class Logger
{
    private static readonly object Gate = new();
    private static string? _path;

    public static void Init(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff}  {message}";
        Console.WriteLine(line);

        if (_path is null)
        {
            return;
        }

        lock (Gate)
        {
            try
            {
                File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
                // 日志失败不能影响主流程。
            }
        }
    }
}
