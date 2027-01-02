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
        public volatile string Status = "running";
        public string? StopReason { get; set; }
        public int? ExitCode { get; set; }
        public long CompletionOrder;
        public DateTime? EndedAt { get; set; }
        public bool Truncated { get; set; }
        public object Gate { get; } = new();
    }

    private static readonly ConcurrentDictionary<int, JobState> Jobs = new();
    private static int _lastJobId;
    private static long _completionOrder;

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

        _ = Task.Run(() => ObserveJobAsync(state, process, timeoutSeconds));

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

        lock (state.Gate)
        {
            var total = state.Output.Length;
            var truncated = state.Truncated;
            offset = Math.Clamp(offset, 0, total);
            tail = tail <= 0 ? 8000 : Math.Min(tail, 200_000);
            var take = Math.Min(tail, total - offset);
            var chunk = state.Output.ToString(offset, take);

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
    }

    /// <summary>取消作业（连同子进程）。</summary>
    public static (bool Ok, string Message) JobCancel(int id)
    {
        if (!Jobs.TryGetValue(id, out var state))
        {
            return (false, $"没有作业 {id}。job list 看现在有哪些。");
        }

        return StopJob(state, "cancelled");
    }

    private static (bool Ok, string Message) StopJob(JobState state, string reason)
    {
        lock (state.Gate)
        {
            if (state.Process is not { } process || state.StopReason != null)
                return (false, $"作业 {state.Id} 已结束或正在停止。");
            try
            {
                if (process.HasExited) return (false, "进程已退出，正在收取剩余输出。");
                process.Kill(entireProcessTree: true);
                state.StopReason = reason;
                return (true, $"已请求结束作业 {state.Id}（pid={state.Pid}）。");
            }
            catch (Exception ex)
            {
                var message = $"作业 {state.Id} 结束失败，可重试：{ex.Message}";
                Append(state, message + "\n");
                return (false, message);
            }
        }
    }

    private const int RetainedJobs = 32;

    private static async Task ObserveJobAsync(JobState state, Process process, int timeoutSeconds)
    {
        using var drain = new CancellationTokenSource();
        using var timer = new CancellationTokenSource();
        using var registration = timer.Token.Register(() => StopJob(state, "timeout"));
        if (timeoutSeconds > 0)
            timer.CancelAfter(TimeSpan.FromSeconds(Math.Min(timeoutSeconds, 4294967)));

        var output = Pump(state, process.StandardOutput, null, drain.Token);
        var error = Pump(state, process.StandardError, "[err] ", drain.Token);
        await process.WaitForExitAsync().ConfigureAwait(false);
        timer.CancelAfter(Timeout.Infinite);
        // 后代进程可能继承管道，不能无限等 EOF。
        drain.CancelAfter(3000);
        await Task.WhenAll(output, error).ConfigureAwait(false);
        lock (state.Gate)
        {
            state.ExitCode = process.ExitCode;
            state.EndedAt = DateTime.Now;
            state.Process = null;
            process.Dispose();
            state.CompletionOrder = Interlocked.Increment(ref _completionOrder);
            state.Status = state.StopReason ?? "exited";
        }

        foreach (var old in Jobs.Values.Where(job => job.Status != "running")
                     .OrderByDescending(job => job.CompletionOrder).Skip(RetainedJobs))
            Jobs.TryRemove(old.Id, out _);
    }

    private static async Task Pump(JobState state, StreamReader reader, string? prefix, CancellationToken token)
    {
        var buffer = new char[4096];
        var lineStart = true;
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (count == 0) break;
                lock (state.Gate)
                {
                    if (state.Truncated) continue;
                    for (var i = 0; i < count; i++)
                    {
                        var ch = buffer[i];
                        if (ch == '\r') continue;
                        if (lineStart && prefix != null) Append(state, prefix);
                        if (state.Output.Length >= JobOutputLimit)
                        {
                            state.Truncated = true;
                            break;
                        }
                        state.Output.Append(ch);
                        lineStart = ch == '\n';
                    }
                }
            }
            if (!lineStart) Append(state, "\n");
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            lock (state.Gate) state.Truncated = true;
        }
    }

    private static void Append(JobState state, string text)
    {
        lock (state.Gate)
        {
            var count = Math.Min(text.Length, JobOutputLimit - state.Output.Length);
            state.Output.Append(text, 0, count);
            state.Truncated |= count < text.Length;
        }
    }

    private static object Describe(JobState state)
    {
        lock (state.Gate)
        {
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
                outputChars = state.Output.Length,
                truncated = state.Truncated,
            };
        }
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
