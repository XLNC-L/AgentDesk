using System.Text;

namespace AgentDesk.Host;

/// <summary>极简文件日志。P0 不引入日志框架。</summary>
internal static class Logger
{
    private static readonly object Gate = new();
    private static string? _path;

    /// <summary>单个日志文件的上限，超了就滚成 .1（只留一份旧的）。</summary>
    private const long MaxBytes = 4L * 1024 * 1024;

    /// <summary>多少行查一次文件大小：每行都 stat 一次太亏，128 行足够及时。</summary>
    private const int SizeCheckEvery = 128;

    private static int _linesSinceCheck;

    public static void Init(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RotateIfNeeded(path);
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
                if (++_linesSinceCheck >= SizeCheckEvery)
                {
                    _linesSinceCheck = 0;
                    RotateIfNeeded(_path);
                }

                File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
                // 日志失败不能影响主流程。
            }
        }
    }

    /// <summary>
    /// 文件超过 MaxBytes 就改名成「.1」再新建。
    /// 之前只有 AppendAllText：长期挂着跑，host.log 会一直长下去没人管，
    /// 实测两天就一百多兆，出问题想翻日志都打不开。
    /// </summary>
    private static void RotateIfNeeded(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxBytes)
            {
                return;
            }

            var backup = path + ".1";
            if (File.Exists(backup))
            {
                File.Delete(backup);
            }

            File.Move(path, backup);
        }
        catch (Exception)
        {
            // 滚不动就继续往原文件写，不能因为日志把服务弄挂。
        }
    }
}
