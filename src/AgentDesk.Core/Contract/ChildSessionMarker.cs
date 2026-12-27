namespace AgentDesk.Core;

/// <summary>
/// 把"当前子会话号"落到磁盘。
/// <para>
/// 用处在关窗那一刻：控制台问 Host 要状态是最准的，但 Host 万一已经不在了，
/// 控制台就没法知道"还有没有一个我们建出来的会话挂着"。有了这个标记文件，
/// 控制台可以自己认领：标记里的 id 还活着，就是我们的会话；标记之外的其他
/// 会话（比如 GameViewer 那边断开的桌面）不是我们的，不去惊动它。
/// </para>
/// </summary>
public static class ChildSessionMarker
{
    private const string DirectoryName = "AgentDesk";
    private const string FileName = "child.session";

    /// <summary>标记文件路径。</summary>
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        DirectoryName,
        FileName);

    /// <summary>记下当前子会话号。</summary>
    public static void Write(uint sessionId)
    {
        if (sessionId == 0)
        {
            Clear();
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, sessionId.ToString());
        }
        catch (IOException)
        {
            // 标记只是兜底线索，写不进去不该影响会话本身。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>读回来；没有标记或内容不合法时返回 0。</summary>
    public static uint Read()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return 0;
            }

            // Windows 重启后可能复用会话号。上次开机留下的标记没有归属证明作用。
            if (File.GetLastWriteTimeUtc(FilePath) < DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64))
                return 0;
            return uint.TryParse(File.ReadAllText(FilePath).Trim(), out var id) && id != uint.MaxValue ? id : 0;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>会话注销/消失后清掉标记。</summary>
    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
