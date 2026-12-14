using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace AgentDesk.Desktop;

/// <summary>
/// 托盘图标的看护：每 15 秒问一次系统"我那个图标还在不在"，并盯着 Explorer 是否重启过。
/// <para>
/// 之前托盘图标会莫名消失，界面上看不出任何线索——因为 WinForms 的 NotifyIcon
/// 在 Explorer 重启或被系统清掉时不会报错，<c>Visible</c> 也照样是 true。
/// 这里做两件事：一是把每一次"丢了 / 又回来了 / 重建了"都写进 background.log，
/// 二是丢了就自己捞回来，不用等用户发现。
/// </para>
/// </summary>
internal sealed class TrayWatchdog : IDisposable
{
    /// <summary>探测间隔。一次探测就是一次 shell IPC，成本很低，但太密也没意义。</summary>
    private const int PollSeconds = 15;

    /// <summary>连续几次探测不到才判定为"真丢了"。第一次失败可能只是 Explorer 正在重启。</summary>
    private const int MissesBeforeRebuild = 2;

    private readonly TrayIcon _tray;
    private readonly DispatcherTimer _timer;

    private HiddenWindow? _window;
    private readonly int _taskbarCreated;

    private int _misses;
    private int _rebuilds;
    private int _explorerPid;
    private bool _sawPresent;
    private bool _disposed;

    public TrayWatchdog(TrayIcon tray)
    {
        _tray = tray;
        _explorerPid = ExplorerPid();

        // TaskbarCreated 是广播消息，message-only 窗口收不到，得用真的顶层隐藏窗口。
        _window = new HiddenWindow();
        _window.CreateHandle(new System.Windows.Forms.CreateParams { Caption = "AgentDesk.TrayWatchdog" });
        _window.Message += OnWindowMessage;

        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");

        BackgroundLog.Write(
            "后台看护已启动 · 托盘 " + _tray.Describe()
            + $" · explorer={_explorerPid} · TaskbarCreated=0x{_taskbarCreated:X}");

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(PollSeconds),
        };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();

        // 建好就探一次：确认图标真的登记进通知区域了，而不是"以为登记了"。
        Poll();
    }

    private void Poll()
    {
        if (_disposed)
        {
            return;
        }

        var pid = ExplorerPid();
        if (pid != _explorerPid)
        {
            BackgroundLog.Write($"Explorer 换了一茬 · {_explorerPid} → {pid} · 通知区域会被重建");
            _explorerPid = pid;
            _misses = 0;
        }

        var handle = _tray.NotifyHandle;
        var id = _tray.NotifyId;
        if (handle == IntPtr.Zero || id == 0)
        {
            // 探测通道没建起来（内部字段改名等），只能记一条，不影响图标本身。
            BackgroundLog.Write("托盘探测不可用 · 取不到内部句柄或 id");
            return;
        }

        var hr = TryGetRect(handle, id, out var rect);
        if (hr == 0)
        {
            if (_misses > 0)
            {
                BackgroundLog.Write($"托盘图标又回来了 · 丢了 {_misses} 次探测 · 位置=({rect.Left},{rect.Top})");
                _sawPresent = true;
                _misses = 0;
            }
            else if (!_sawPresent)
            {
                _sawPresent = true;
                BackgroundLog.Write($"托盘图标在位 · 位置=({rect.Left},{rect.Top})-({rect.Right},{rect.Bottom})");
            }

            return;
        }

        _misses++;
        BackgroundLog.Write(
            $"托盘图标探测不到（第 {_misses} 次） · hr=0x{hr:X8} · Visible={_tray.Visible} · explorer={_explorerPid}");

        if (_misses >= MissesBeforeRebuild)
        {
            Rebuild("连续探测不到");
        }
    }

    private void Rebuild(string why)
    {
        _rebuilds++;
        var ok = _tray.ReAdd();
        _misses = 0;

        // 重建只是"发出去了"，下一次探测到才算真的回来了——让它再记一行"在位"。
        _sawPresent = false;

        BackgroundLog.Write($"托盘图标重建（第 {_rebuilds} 次） · 起因={why} · 结果={(ok ? "已重新登记" : "仍不可见")}");
    }

    private void OnWindowMessage(int message)
    {
        if (message != _taskbarCreated || _taskbarCreated == 0)
        {
            return;
        }

        BackgroundLog.Write("收到 TaskbarCreated · Explorer 重启了通知区域");

        // Explorer 刚起来时通知区域还没就绪，立刻补加会被丢掉，等两秒再看。
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();

            if (_disposed)
            {
                return;
            }

            var hr = TryGetRect(_tray.NotifyHandle, _tray.NotifyId, out _);
            if (hr == 0)
            {
                BackgroundLog.Write("TaskbarCreated 之后图标还在 · 不用管");
                return;
            }

            Rebuild("TaskbarCreated 之后图标没了");
        };
        timer.Start();
    }

    private static int TryGetRect(IntPtr handle, int id, out RECT rect)
    {
        var identifier = new NOTIFYICONIDENTIFIER
        {
            cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = handle,
            uID = (uint)id,
        };

        return Shell_NotifyIconGetRect(ref identifier, out rect);
    }

    /// <summary>当前登录会话里的 explorer。取第一个就够——同一会话里只跑一个。</summary>
    private static int ExplorerPid()
    {
        try
        {
            var found = Process.GetProcessesByName("explorer");
            return found.Length == 0 ? 0 : found[0].Id;
        }
        catch
        {
            return 0;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    private sealed class HiddenWindow : System.Windows.Forms.NativeWindow
    {
        public event Action<int>? Message;

        protected override void WndProc(ref System.Windows.Forms.Message m)
        {
            Message?.Invoke(m.Msg);
            base.WndProc(ref m);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();

        if (_window is not null)
        {
            _window.Message -= OnWindowMessage;
            _window.DestroyHandle();
            _window = null;
        }

        BackgroundLog.Write("后台看护已停止");
    }
}