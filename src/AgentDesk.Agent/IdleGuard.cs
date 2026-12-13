using System.Runtime.InteropServices;

namespace AgentDesk.Agent;

/// <summary>
/// 子会话里没人动手的时候，Windows 会按屏保 / 空闲策略把桌面锁上。
/// 一锁上 agent 就彻底瞎了：抓屏直接 BitBlt 失败（错误码 0），点也点不动，
/// 现场表现为「过几分钟画面就变成解锁电脑，只能注销重开」。
/// <para>
/// 这里常驻一条后台线程，每 40 秒做两件事：重新声明"这个会话有人在用"，
/// 再把光标原地抖一个像素（0,+1 然后 0,-1，视觉上看不出来），
/// 让系统的空闲计时器归零。只作用于本进程所在的子会话，不碰用户在控制台的会话。
/// </para>
/// </summary>
internal static class IdleGuard
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;
    private const uint MouseEventMove = 0x0001;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

    public static void Start()
    {
        var thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "IdleGuard",
        };
        thread.Start();
    }

    private static void Loop()
    {
        while (true)
        {
            try
            {
                // 声明"显示器和系统都别睡"，这条对同一会话的所有线程都算数。
                SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);

                // 屏保能靠上面那句压住，但"机器空闲多久自动锁屏"这类策略只认真实输入，
                // 所以还得抖一下光标。位移一进一出，光标最后回到原处。
                mouse_event(MouseEventMove, 0, 1, 0, UIntPtr.Zero);
                mouse_event(MouseEventMove, 0, -1, 0, UIntPtr.Zero);
            }
            catch
            {
                // 抖不动不影响主流程，下一轮再来。
            }

            Thread.Sleep(TimeSpan.FromSeconds(40));
        }
    }
}