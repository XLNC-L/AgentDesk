using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentDesk.Core;
using AgentDesk.Core.Contract;
using AgentDesk.Host.Agent;
using AgentDesk.Host.Safety;
using AgentDesk.Session;
using AgentDesk.Session.Interop;

namespace AgentDesk.Host.Ipc;

internal sealed partial class IpcServer
{
    /// <summary>
    /// status 里的 agentRttMs 只有真正转发过命令才会有值，会话空闲时一直是 -1，看着像坏了。
    /// 这里按 30 秒的间隔补一次 ping：只有会话在跑才探，探不到就保留旧值，别让 status 卡在超时上。
    /// </summary>
    private void MaybeProbeAgentRtt()
    {
        if (_controller.State is not SessionState.Running)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _agentRttAt) < 30_000)
        {
            return;
        }

        // 先记时刻：探活失败时也要等下一个窗口再试，不能每轮 status 都去撞 2 秒超时。
        Volatile.Write(ref _agentRttAt, now);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _agent.Send(AgentCommands.Ping, new { }, 2000);
            watch.Stop();
            Volatile.Write(ref _lastAgentRttMs, (int)watch.ElapsedMilliseconds);
        }
        catch (Exception)
        {
            // Agent 没连上 / 超时：保留上一次的值。
        }
    }

    /// <summary>
    /// 人接管画面期间把 agent 的指示圈临时收掉：人自己在动手，画面上还挂着圈只会让人以为是卡住了。
    /// 交回（接管结束）时再放开。这是临时状态，不改变用户自己的 --on/--off 选择。
    /// </summary>
    private void MutePointer(bool mute)
    {
        // 这条一旦丢了，Agent 那边就一直停在旧的静音状态：接管结束、圈再也回不来。
        // 所以不能只看"没抛异常"，得看回执 ok；失败补一次，还不行就写日志留痕。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var reply = Forward(AgentCommands.Pointer, new { mute });
                if (ReplyOk(reply))
                {
                    return;
                }

                _log($"指示圈{(mute ? "静音" : "放开")}被拒（第 {attempt + 1} 次）：{reply}");
            }
            catch (Exception ex)
            {
                _log("转发指示圈静音失败：" + ex.Message);
            }

            Thread.Sleep(200);
        }
    }

    /// <summary>Agent 的回执是不是 ok=true。解析失败一律当失败处理。</summary>
    private static bool ReplyOk(string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("ok", out var ok)
                   && ok.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    private string Forward(string agentCommand, object? arguments, bool prune = true)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var reply = _agent.Send(agentCommand, arguments, TimeoutFor(agentCommand, arguments));
            watch.Stop();
            Volatile.Write(ref _lastAgentRttMs, (int)watch.ElapsedMilliseconds);
            Volatile.Write(ref _agentRttAt, Environment.TickCount64);

            if (prune && agentCommand is (AgentCommands.Capture or AgentCommands.CaptureAnnotated or AgentCommands.Ocr))
            {
                PruneShots();
            }

            return reply;
        }
        catch (AgentTimeoutException timeout)
        {
            watch.Stop();
            _log($"转发 {agentCommand} 超时：{timeout.Message}");
            BeginAgentRecovery(timeout);
            return JsonSerializer.Serialize(new ResponseDto(false,
                $"{CommandText.Describe(agentCommand)}（{agentCommand}）超过 {timeout.TimeoutMs / 1000.0:0.#} 秒没回，"
                + "Agent 卡住了。已断开这条连接并在会话里重新拉起 Agent，大约 5 秒。"
                + "先跑 status 看到「Agent 运行中」再继续；这条命令的结果拿不到了。"), JsonOptions);
        }
        catch (Exception ex)
        {
            _log($"转发 {agentCommand} 失败：{ex}");

            // Agent 进程没了：连接是断的，命令会立刻失败，等不到超时。就地补一次重拉。
            if (_controller.State == SessionState.Running
                && ex is InvalidOperationException
                && (ex.Message.Contains("没连进来", StringComparison.Ordinal)
                    || ex.Message.Contains("连接已断开", StringComparison.Ordinal)))
            {
                BeginAgentRelaunch("Agent 掉线了（进程不在），正在会话里重新拉起");
                return JsonSerializer.Serialize(new ResponseDto(false,
                    "Agent 掉线了（进程不在），已经在会话里重新拉起，大约 5 秒。"
                    + "过几秒再试；这条命令没有执行，别当成已经做完了。"), JsonOptions);
            }

            // 参数错、状态不对这类，消息本身就是给人看的说明，别在前面糊一个异常类名。
            var text = ex is ArgumentException or InvalidOperationException or TimeoutException
                ? ex.Message
                : ex.GetType().Name + ": " + ex.Message;
            return JsonSerializer.Serialize(new ResponseDto(false, text), JsonOptions);
        }
    }

    /// <summary>
    /// 会话还活着、Agent 进程却没了：直接在这个会话里把 Agent 补回来。
    /// 跟"卡住"不是一条路——卡住是命令超时才发现，掉线是连接直接断，必须单独兜住。
    /// </summary>
    private void EnsureAgentAlive()
    {
        if (_controller.State != SessionState.Running || _agent.Status().Connected)
        {
            return;
        }

        if (DateTime.UtcNow.Ticks < Volatile.Read(ref _agentRetryAfterTicks))
        {
            return;
        }

        BeginAgentRelaunch("Agent 掉线了（进程不在），正在会话里重新拉起");
    }

    /// <summary>重拉 Agent：只跑一份，成功后在状态里挂 4 秒"刚自动恢复"。</summary>
    private void BeginAgentRelaunch(string note)
    {
        if (Interlocked.CompareExchange(ref _agentRecovering, 1, 0) != 0)
        {
            return;
        }

        _agentRecoveryNote = note;
        _log(note);

        _ = Task.Run(async () =>
        {
            var recovered = false;
            try
            {
                var relaunched = await _controller.RelaunchAgentAsync().ConfigureAwait(false);
                _log(relaunched ? "已重新拉起 Agent，等它连回来" : "重新拉起 Agent 失败（会话可能已经不在了）");

                for (var i = 0; i < 40; i++)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (_agent.Status().Connected)
                    {
                        recovered = true;
                        _log("Agent 已重新连入，恢复完成");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log("自动重新拉起 Agent 失败：" + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _agentRecovering, 0);

                if (recovered)
                {
                    _agentRecoveryNote = "刚自动恢复：Agent 掉线（进程不在），已重新拉起并连回";
                    _ = Task.Delay(4000).ContinueWith(_ =>
                    {
                        if (_agentRecoveryNote?.StartsWith("刚自动恢复") == true)
                        {
                            _agentRecoveryNote = null;
                        }
                    }, TaskScheduler.Default);
                }
                else
                {
                    _agentRecoveryNote = null;
                    // 没拉起来就别每次轮询都再撞一次，歇 30 秒。
                    Volatile.Write(ref _agentRetryAfterTicks, DateTime.UtcNow.AddSeconds(30).Ticks);
                }
            }
        });
    }

    /// <summary>
    /// 截图/OCR 每次都落一张 PNG，长期跑会无声吃满硬盘（实测 120 条命令涨 100 张、180 MB）。
    /// 每写 20 张扫一次目录：只留最近 200 张、总量 300 MB 以内，多的从最旧的删。
    /// </summary>
    private void PruneShots()
    {
        if (Interlocked.Increment(ref _shotWrites) % 10 != 0)
        {
            return;
        }

        try
        {
            var dir = new DirectoryInfo(_shotDirectory);
            if (!dir.Exists)
            {
                return;
            }

            var files = dir.GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            const long limit = 300L * 1024 * 1024;

            // 每 10 张才清一次，所以要给下一批留出余量：收到 190，目录里任何时候都超不过 200。
            const int keep = 190;

            for (var i = files.Count - 1; i >= 0; i--)
            {
                // 删掉第 i 个之后，还剩 i 个：两个条件都不超了就收手。
                if (i < keep && total <= limit)
                {
                    break;
                }

                total -= files[i].Length;
                try
                {
                    files[i].Delete();
                }
                catch (Exception)
                {
                    // 正被别的程序读着（agent 在看图），下一轮再删。
                }
            }
        }
        catch (Exception ex)
        {
            _log("清理截图目录失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 单条命令等多久算卡住。默认 8 秒，shell --wait N 按 N+5 秒算（它本来就要等进程退出）。
    /// AGENTDESK_CMD_TIMEOUT_MS 可以整体调小，排障和压测时用。
    /// </summary>
    private static int TimeoutFor(string agentCommand, object? arguments)
    {
        var configured = Environment.GetEnvironmentVariable("AGENTDESK_CMD_TIMEOUT_MS");
        var fallback = int.TryParse(configured, out var custom) && custom >= 200 ? custom : 8000;

        if (agentCommand == AgentCommands.WaitUia &&
            arguments?.GetType().GetProperty("timeoutMs")?.GetValue(arguments) is int requested)
            return Math.Max(fallback, Math.Clamp(requested, 200, 120000) + 5000);

        if (agentCommand == AgentCommands.Shell && arguments is not null)
        {
            var wait = arguments.GetType().GetProperty("wait")?.GetValue(arguments) as int?;
            if (wait is > 0)
            {
                return Math.Min(wait.Value + 5000, 180_000);
            }
        }

        return fallback;
    }

    /// <summary>
    /// Agent 卡死后的自愈：结束卡住的旧进程 → 在当前会话里重新拉起 Agent → 等它连回来。
    /// 只跑一份，恢复期间其它命令会立刻拿到"Agent 没连入"，不会再各等 8 秒。
    /// </summary>
    private void BeginAgentRecovery(AgentTimeoutException timeout)
    {
        if (Interlocked.CompareExchange(ref _agentRecovering, 1, 0) != 0)
        {
            return;
        }

        _agentRecoveryNote = $"Agent 卡在「{timeout.Command}」（{timeout.TimeoutMs / 1000.0:0.#} 秒没回），"
                             + "已断开连接，正在重新拉起";
        _log(_agentRecoveryNote);

        _ = Task.Run(async () =>
        {
            var recovered = false;
            try
            {
                // 卡死的旧进程先结束：它多半还在 UIA 里死等，留着会一直占着子会话的输入队列。
                if (timeout.AgentPid > 0)
                {
                    try
                    {
                        using var stuck = System.Diagnostics.Process.GetProcessById(timeout.AgentPid);
                        stuck.Kill();
                        _log($"已结束卡住的 Agent 进程 pid={timeout.AgentPid}");
                    }
                    catch (Exception ex)
                    {
                        _log($"结束旧 Agent 进程失败（可能已退出）：{ex.Message}");
                    }
                }

                var relaunched = await _controller.RelaunchAgentAsync().ConfigureAwait(false);
                _log(relaunched ? "已重新拉起 Agent，等它连回来" : "重新拉起 Agent 失败（会话可能已经不在了）");

                for (var i = 0; i < 40; i++)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (_agent.Status().Connected)
                    {
                        recovered = true;
                        _log("Agent 已重新连入，恢复完成");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log("自动恢复 Agent 失败：" + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _agentRecovering, 0);

                // 重拉一个进程通常只要半秒，而控制台一秒才轮询一次：note 立刻清掉，
                // 界面上一闪都看不见，人只会觉得"刚才怎么没反应"。成功时把结果多挂 4 秒。
                if (recovered)
                {
                    _agentRecoveryNote = $"刚自动恢复：Agent 卡在「{timeout.Command}」"
                                         + $"（{timeout.TimeoutMs / 1000.0:0.#} 秒没回），已重新拉起并连回";
                    _ = Task.Delay(4000).ContinueWith(_ =>
                    {
                        if (_agentRecoveryNote?.StartsWith("刚自动恢复") == true)
                        {
                            _agentRecoveryNote = null;
                        }
                    }, TaskScheduler.Default);
                }
                else
                {
                    _agentRecoveryNote = null;
                }
            }
        });
    }
}
