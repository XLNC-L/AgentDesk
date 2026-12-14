using System.IO;
using System.Text;

namespace AgentDesk.Desktop;

/// <summary>
/// 后台动作日志：只记"看不见的那条线"——进程起落、托盘图标的生老病死、
/// Explorer 重启、后台服务拉起。界面上的操作留在 desktop.log 里。
/// <para>
/// 单独一个文件的原因：托盘图标消失是偶发的，等出事再翻 desktop.log，
/// 界面噪音会把它埋掉。这里一行一个事件，直接看时间戳就知道"什么时候没的"。
/// 行首带完整日期，因为这个文件会跨天挂着。
/// </para>
/// </summary>
internal static class BackgroundLog
{
    private static readonly object Gate = new();

    /// <summary>单个文件上限：超了滚成 .1，只留一份旧的。</summary>
    private const long MaxBytes = 2L * 1024 * 1024;

    private static int _linesSinceCheck;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk", "logs", "background.log");

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  [pid {Environment.ProcessId}]  {message}";
        var path = FilePath;

        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                if (++_linesSinceCheck >= 64)
                {
                    _linesSinceCheck = 0;
                    RotateIfNeeded(path);
                }

                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // 日志失败不影响使用：托盘该转还得转。
            }
        }
    }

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
        catch
        {
            // 滚不动就继续往原文件写。
        }
    }
}