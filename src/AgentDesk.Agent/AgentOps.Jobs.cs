using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace AgentDesk.Agent;

/// <summary>
/// 后台作业：起完立刻返回作业号，输出留在 Agent 内存里，靠 <c>job output</c> 增量取。
/// <para>
/// 和 <c>shell --wait</c> 的区别是"不堵命令通道"：编译、下载、渲染那种几分钟的活，
/// 拿着 wait 会让后面所有命令排队，中途也没法看进度。
/// </para>
/// </summary>
internal static partial class AgentOps
{
    /// <summary>一个作业最多留这么多字符的输出，再多只标记"截断了"，不再往里塞。</summary>
    private const int JobOutputLimit = 1024 * 1024;

    private sealed class JobState
    {
        public required int Id { get; init; }
        public required string Path { get; init; }
        public required string Arguments { get; init; }
        public required DateTime StartedAt { get; init; }
        public int Pid { get; set; }
        public Process? Process { get; set; }
        public StringBuilder Output { get; } = new();
        public string Status { get; set; } = "running";
        public int? ExitCode { get; set; }
        public DateTime? EndedAt { get; set; }
        public bool Truncated { get; set; }
        public object Gate { get; } = new();
    }

    private static readonly ConcurrentDictionary<int, JobState> Jobs = new();
    private static int _lastJobId;

    /// <summary>
    /// 子进程输出按系统 OEM 代码页解（中文系统就是 936）。ping、ipconfig、tasklist 这些
    /// 控制台程序吐的都不是 UTF-8，按 UTF-8 解就全是问号方块。真要走 UTF-8 的程序
    /// （python、node、git）可以在命令里自己 chcp 65001，或者别用 job。
    /// </summary>
    private static readonly Encoding JobEncoding = ResolveJobEncoding();

    private static Encoding ResolveJobEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            // 不能信 CurrentCulture：这台机器区域格式是英文时它给出 437，中文输出就全花了。
            // GetOEMCP 拿的是系统装的那套 OEM 代码页（中文 Windows = 936），跟控制台程序一致。
            var codePage = (int)GetOEMCP();
            if (codePage <= 0)
            {
                codePage = 936;
            }

            return Encoding.GetEncoding(codePage);
        }
        catch (Exception)
        {
            return new UTF8Encoding(false);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    /// <summary>起一个不该堵住命令通道的活。起来立刻返回作业号。</summary>
    public static (bool Ok, string Message, object? Data) JobRun(string? path, string? arguments, int timeoutSeconds)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, "job run 需要 --path，比如 --path cmd.exe --args \"/c dir\"。", null);
        }

        var id = Interlocked.Increment(ref _lastJobId);
        var state = new JobState
        {
            Id = id,
            Path = path!,
            Arguments = arguments ?? string.Empty,
            StartedAt = DateTime.Now,
        };

        var startInfo = new ProcessStartInfo
        {
            FileName = path!,
            Arguments = arguments ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = JobEncoding,
            StandardErrorEncoding = JobEncoding,
        };

        Process process;
        try
        {
            process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException("进程没起来（Process.Start 返回 null）。");
        }
        catch (Exception ex)
        {
            return (false, $"{path} 起不来：{ex.Message}", null);
        }

        state.Process = process;
        state.Pid = process.Id;
        Jobs[id] = state;

        _ = Task.Run(() => Pump(state, process.StandardOutput, null));
        _ = Task.Run(() => Pump(state, process.StandardError, "[err] "));

        _ = Task.Run(() =>
        {
            try
            {
                process.WaitForExit();
                state.ExitCode = process.ExitCode;
            }
            catch (Exception)
            {
                // 被别的途径收走了，退出码拿不到就不写
            }

            state.EndedAt = DateTime.Now;
            if (state.Status == "running")
            {
                state.Status = "exited";
            }
        });

        if (timeoutSeconds > 0)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)).ConfigureAwait(false);
                if (state.Status != "running")
                {
                    return;
                }

                state.Status = "timeout";
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // 已经自己退了
                }

                Append(state, $"! {timeoutSeconds} 秒到了还没结束，已连同子进程一起收掉");
            });
        }

        return (true,
            $"已起作业 {id}（pid={state.Pid}）：{Path.GetFileName(state.Path)}。"
            + $"用 job output --id {id} 看输出，job cancel --id {id} 收掉。",
            Describe(state));
    }

    /// <summary>列所有作业，新的在前。</summary>
    public static object ListJobs() =>
        Jobs.Values
            .OrderByDescending(job => job.Id)
            .Select(Describe)
            .ToArray();

    /// <summary>取作业输出的一段。<paramref name="offset"/> 上次返回的 offset，下次从那里接着取。</summary>
    public static (bool Ok, string Message, object? Data) JobOutput(int id, int offset, int tail)
    {
        if (!Jobs.TryGetValue(id, out var state))
        {
            return (false, $"没有作业 {id}。job list 看现在有哪些（Agent 重启过的话，之前的作业号就没了）。", null);
        }

        string text;
        bool truncated;
        lock (state.Gate)
        {
            text = state.Output.ToString();
            truncated = state.Truncated;
        }

        var total = text.Length;
        offset = Math.Clamp(offset, 0, total);
        tail = tail <= 0 ? 8000 : Math.Min(tail, 200_000);
        var take = Math.Min(tail, total - offset);
        var chunk = text.Substring(offset, take);

        var data = new
        {
            id = state.Id,
            status = state.Status,
            exitCode = state.ExitCode,
            text = chunk,
            offset = offset + take,
            total,
            more = offset + take < total,
            truncated,
        };

        var head = $"作业 {id} {StatusText(state)}，输出 {offset}–{offset + take}/{total} 字符";
        if (chunk.Length == 0)
        {
            head += offset == 0 ? "（还没有输出）" : "（没有新输出）";
        }

        if (offset + take < total)
        {
            head += "；还有没取完的，用新 offset 再取一次";
        }

        if (truncated && offset + take >= total)
        {
            head += "；后面超出上限的部分没留";
        }

        return (true, head, data);
    }

    /// <summary>取消作业（连同子进程）。</summary>
    public static (bool Ok, string Message) JobCancel(int id)
    {
        if (!Jobs.TryGetValue(id, out var state))
        {
            return (false, $"没有作业 {id}。job list 看现在有哪些。");
        }

        if (state.Status != "running")
        {
            return (false, $"作业 {id} 已经{StatusText(state)}，不用取消。");
        }

        state.Status = "cancelled";
        try
        {
            state.Process?.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            return (false, $"作业 {id} 标成取消了，但结束进程时出错：{ex.Message}");
        }

        Append(state, "! 已按请求取消");
        return (true, $"已取消作业 {id}（pid={state.Pid}，连同子进程）。");
    }

    private static async Task Pump(JobState state, StreamReader reader, string? prefix)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                Append(state, prefix is null ? line : prefix + line);
            }
        }
        catch (Exception)
        {
            // 进程被杀时管道会断，不算错误
        }
    }

    private static void Append(JobState state, string line)
    {
        lock (state.Gate)
        {
            if (state.Output.Length >= JobOutputLimit)
            {
                state.Truncated = true;
                return;
            }

            state.Output.Append(line).Append('\n');
        }
    }

    private static object Describe(JobState state)
    {
        int chars;
        lock (state.Gate)
        {
            chars = state.Output.Length;
        }

        return new
        {
            id = state.Id,
            path = state.Path,
            args = state.Arguments,
            pid = state.Pid,
            status = state.Status,
            exitCode = state.ExitCode,
            startedAt = state.StartedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            endedAt = state.EndedAt?.ToString("yyyy-MM-dd HH:mm:ss"),
            outputChars = chars,
            truncated = state.Truncated,
        };
    }

    private static string StatusText(JobState state) => state.Status switch
    {
        "running" => "还在跑",
        "exited" => $"已结束（退出码 {state.ExitCode?.ToString() ?? "未知"}）",
        "cancelled" => "已取消",
        "timeout" => "超时被收掉",
        _ => state.Status,
    };
}
