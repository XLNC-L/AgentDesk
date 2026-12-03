using System.Threading;

namespace AgentDesk.Desktop;

/// <summary>
/// 单实例：控制台只该有一个。
/// <para>
/// 以前双击第二次会再起一个进程，两个都连同一个 Host——两个托盘图标、两套轮询，
/// 设置互相覆盖，注销一注销就把另一个的画面踢掉，`Get-Process AgentDesk | Stop-Process`
/// 还会连带把正在用的那个杀掉。
/// </para>
/// <para>
/// 做法：命名互斥 + 一对命名事件。后起的那个先"敲一下门"（Activate），老实例回一声（Ack）
/// 并把自己亮到前台，敲门的人立刻退出。没人应（比如老实例正在为提权重开、马上要退），
/// 就等互斥让出来，等到了就正常接管——这条是给"提权重开"那零点几秒的交接窗口留的。
/// </para>
/// <para>
/// 互斥故意不归 UI 线程所有：界面线程卡死时还要能把它交出去（见 <see cref="ReleaseForRestart"/>），
/// 线程自己持有的互斥锁，别的线程是释放不了的。
/// </para>
/// </summary>
internal static class SingleInstance
{
    private const string MutexName = @"Local\AgentDesk.Console.Single";
    private const string ActivateName = @"Local\AgentDesk.Console.Activate";
    private const string AckName = @"Local\AgentDesk.Console.ActivateAck";

    private static EventWaitHandle? _stop;
    private static ManualResetEventSlim? _released;

    /// <summary>别人敲门了：把已有窗口亮到前台（在 UI 线程上执行）。</summary>
    public static event Action? Activated;

    /// <summary>
    /// 拿独占权。true = 这次由我来跑；false = 已经有控制台在跑（已经叫过了），这次该退出。
    /// </summary>
    public static bool TryTakeOwnership(TimeSpan? handover = null)
    {
        try
        {
            var wait = handover ?? TimeSpan.FromSeconds(10);
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var owner = new Thread(() => OwnerLoop(result, wait))
            {
                IsBackground = true,
                Name = "AgentDesk.SingleOwner",
            };
            owner.Start();

            // 最多等到"另一位退出"的那条上限，再兜两秒余量。
            if (!result.Task.Wait(wait + TimeSpan.FromSeconds(5)))
            {
                App.Log("单实例检查超时，按独占继续");
                return true;
            }

            return result.Task.Result;
        }
        catch (Exception ex)
        {
            // 互斥本身出问题不该影响开程序。
            App.Log("单实例检查失败：" + ex.Message);
            return true;
        }
    }

    /// <summary>
    /// 自愈重启前先把地盘让出来：停掉守候线程、关掉事件、放掉互斥。
    /// 不放的话新进程敲得到门（守候线程还活着），会以为自己多余、直接退出，结果一个窗口都不剩。
    /// </summary>
    public static void ReleaseForRestart(TimeSpan timeout)
    {
        try
        {
            _stop?.Set();
            var released = _released;
            if (released is null || !released.Wait(timeout))
            {
                App.Log("让出单实例互斥超时，照样继续重开");
            }
        }
        catch (Exception ex)
        {
            App.Log("让出单实例互斥失败：" + ex.Message);
        }
    }

    /// <summary>守候线程：持有互斥 → 回应敲门 → 收到停止信号后放锁收工。</summary>
    private static void OwnerLoop(TaskCompletionSource<bool> result, TimeSpan handover)
    {
        Mutex? mutex = null;
        EventWaitHandle? activate = null;
        EventWaitHandle? ack = null;
        try
        {
            mutex = new Mutex(true, MutexName, out var created);
            if (!created)
            {
                // 先敲门：有人应说明确实有一个活着的控制台，把它叫到前台就行。
                if (Knock(TimeSpan.FromMilliseconds(800)))
                {
                    mutex.Dispose();
                    result.TrySetResult(false);
                    return;
                }

                // 没人应：多半是"提权重开"那一下新旧并存，旧的那个正在退出。
                try
                {
                    if (!mutex.WaitOne(handover))
                    {
                        mutex.Dispose();
                        result.TrySetResult(false);
                        return;
                    }

                    App.Log("等到了上一个实例退出，这次由我接管");
                }
                catch (AbandonedMutexException)
                {
                    App.Log("上一个实例异常退出，互斥归我");
                }
            }

            // 占住地盘之后才开始应答敲门：反过来的话，自己还没准备好就先被别人叫走了。
            _stop = new EventWaitHandle(false, EventResetMode.ManualReset);
            _released = new ManualResetEventSlim(false);
            activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateName);
            ack = new EventWaitHandle(false, EventResetMode.AutoReset, AckName);

            result.TrySetResult(true);

            var handles = new WaitHandle[] { activate, _stop };
            while (true)
            {
                if (WaitHandle.WaitAny(handles) != 0)
                {
                    break;
                }

                try
                {
                    ack.Set();
                }
                catch
                {
                    // 对方等不及走了，不影响自己。
                }

                try
                {
                    Activated?.Invoke();
                }
                catch (Exception ex)
                {
                    App.Log("响应第二次启动失败：" + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("单实例守候线程出错：" + ex.Message);
            result.TrySetResult(true);
        }
        finally
        {
            try
            {
                activate?.Dispose();
                ack?.Dispose();
                mutex?.ReleaseMutex();
                mutex?.Dispose();
            }
            catch
            {
                // 退出路径上的清理失败无所谓。
            }

            _released?.Set();
        }
    }

    /// <summary>敲一下门，等对方回话。true = 有活着的实例接了这一下。</summary>
    private static bool Knock(TimeSpan timeout)
    {
        try
        {
            using var activate = EventWaitHandle.OpenExisting(ActivateName);
            using var ack = EventWaitHandle.OpenExisting(AckName);
            ack.Reset();
            activate.Set();
            return ack.WaitOne(timeout);
        }
        catch (Exception ex)
        {
            App.Log("敲门没敲通：" + ex.Message);
            return false;
        }
    }
}
