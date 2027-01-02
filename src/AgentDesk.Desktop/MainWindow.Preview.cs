using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AgentDesk.Core.Contract;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using UiButton = Wpf.Ui.Controls.Button;

namespace AgentDesk.Desktop;

public partial class MainWindow
{
    /// <summary>
    /// 专注模式：点「画中画」就把主窗口收起来，只留那个置顶小窗。
    /// 点 × 收起画中画，点「恢复」或双击画面回到主界面。
    /// </summary>
    private void OnPipClick(object sender, RoutedEventArgs e)
    {
        if (_pip is { IsVisible: true })
        {
            // 主窗口还看得见的时候点按钮，等于退出专注模式。
            ExitFocusMode();
            return;
        }

        EnterFocusMode();
    }

    /// <summary>
    /// 画中画有没有东西可看：得有一个真在跑的会话。注销 / 空闲 / 失败时都没有，
    /// 这时候点它只会顺带把新会话建起来，用户会以为注销没生效。
    /// </summary>
    private static bool PipAvailable(StatusDto? status) =>
        status is { ChildSessionId: > 0 }
        && status.State is not ("Idle" or "LoggingOff" or "LoggedOff" or "Failed");

    /// <summary>进专注模式：只留小窗，主窗口（和任务栏图标）一起收掉。托盘的「专注模式」走同一条路。</summary>
    private void EnterFocusMode()
    {
        // 兜底：托盘菜单和按钮都已经变灰了，这里再拦一道，防的是状态还没轮询过来的那几百毫秒。
        if (!PipAvailable(_lastStatus))
        {
            ActionText.Text = "还没有分身会话，画中画没有画面可看";
            return;
        }

        ShowSessionPreview(activate: true);
    }

    private readonly PreviewPolicy _previewPolicy = new();

    private void UpdateSessionPreview(StatusDto? status)
    {
        var action = _previewPolicy.Update(status, App.Settings.AutoPictureInPicture, _pip?.IsVisible == true);
        if (action == PreviewAction.Close)
        {
            // Closed 会停止抓帧、清空引用。不要走手动「恢复」路径，以免唤起主窗口。
            _pip?.Close();
            return;
        }
        if (action == PreviewAction.Show)
            ShowSessionPreview(activate: false);
        else if (_pip is { IsVisible: true })
        {
            _pip.UpdateStatus(status);
            SetPipState(status?.State == "Running");
        }
    }

    private void DismissPreview()
    {
        if (_pip is not { IsVisible: true }) return;
        _previewPolicy.Dismiss(_lastStatus?.ChildSessionId ?? 0);
        _pip.RefreshPause();
        _pip.Hide();
        SetPipState(false);
    }

    private void ShowSessionPreview(bool activate)
    {
        var pip = EnsurePip();
        pip.ShowAgain(activate);

        // 跨屏之后 HWND 的 DPI 有可能还停在原来那块的档位上：这时窗口在系统里"可见、置顶、
        // 坐标也在屏内"，但 DWM 一个像素都不合成，屏幕上什么都看不到，而且这个 HWND 之后
        // 怎么 Show 都不会再出来（实测主屏 96、窗口 144，点画中画只剩托盘能点）。
        // 唯一的解法是丢掉重建。
        if (!pip.DpiMatchesMonitor)
        {
            App.Log($"画中画 DPI 与所在屏不一致（{pip.DpiText()}），丢弃重建");
            DropPip();
            pip = EnsurePip();
            pip.ShowAgain(activate);
            if (!pip.DpiMatchesMonitor)
            {
                App.Log($"画中画重建后仍不一致（{pip.DpiText()}）");
                DropPip();
                // 自动弹出的预览失败时保持后台运行，手动进入专注模式失败时恢复主窗口。
                if (activate || _pipOffscreen)
                {
                    BringToFront();
                    ActionText.Text = "画中画没能显示出来，已回到主界面";
                }
                return;
            }
            App.Log($"画中画重建完成（{pip.DpiText()}）");
        }

        pip.UpdateStatus(_lastStatus);
        SetPipState(true);
        if (!activate) return; // 自动预览不改变控制台可见性，也不抢前台焦点。
        ActionText.Text = "已进入专注模式：鼠标移上去点「恢复」回来";

        // 主窗口离开人眼前，屏幕只剩小窗，任务栏图标一起消失。
        // 注意这里**不能**用 Hide()：那会把 RDP 控件的宿主窗口一起藏掉，
        // 连接随之丢掉，点「恢复」时要重新建连（实测 3~7 秒，失败重试时几十秒）。
        // 换成挪到屏幕外：窗口在系统里始终可见，RDP 连接一秒都不断，恢复是瞬时的。
        MoveOffscreenForPip();
    }

    /// <summary>
    /// 专注模式把主窗口挪到屏幕外：任务栏图标收起、坐标出屏，但窗口仍然 WS_VISIBLE，
    /// RDP 控件继续收画面。回来时由 <see cref="RestoreFromPipOffscreen"/> 挪回原处。
    /// </summary>
    private void MoveOffscreenForPip()
    {
        if (_pipOffscreen)
        {
            return;
        }

        _pipSavedShowInTaskbar = ShowInTaskbar;
        _pipSavedLeft = double.IsNaN(Left) ? ActualWidth : Left;
        _pipSavedTop = double.IsNaN(Top) ? ActualHeight : Top;
        _pipOffscreen = true;

        ShowInTaskbar = false;
        Left = -32000;
        Top = -32000;
        App.Log($"专注模式：主窗口挪到屏幕外（{_pipSavedLeft:F0},{_pipSavedTop:F0}），画面连接保持");
    }

    /// <summary>从专注模式回来：任务栏图标和坐标还原。没进过专注模式就什么都不做。</summary>
    private void RestoreFromPipOffscreen()
    {
        if (!_pipOffscreen)
        {
            return;
        }

        _pipOffscreen = false;
        ShowInTaskbar = _pipSavedShowInTaskbar;

        if (!double.IsNaN(_pipSavedLeft))
        {
            Left = _pipSavedLeft;
        }

        if (!double.IsNaN(_pipSavedTop))
        {
            Top = _pipSavedTop;
        }

        if (!DpiGuard.OnMonitor(DpiGuard.Handle(this)))
        {
            var area = DpiGuard.PrimaryWorkAreaDip();
            Left = area.Left + Math.Max(0, (area.Width - ActualWidth) / 2);
            Top = area.Top + Math.Max(0, (area.Height - ActualHeight) / 2);
            App.Log("原显示器不可用，主窗口已移回主屏");
        }

        App.Log("已从专注模式回来：主窗口挪回原处，没有重连画面");
    }

    /// <summary>
    /// 画中画窗口只留一个实例；坏掉（DPI 对不上、被系统关掉）时由 <see cref="DropPip"/> 清空后重建。
    /// </summary>
    private PipWindow EnsurePip()
    {
        if (_pip is not null) return _pip;

        var pip = new PipWindow(this);
        pip.RestoreRequested += ExitFocusMode;
        pip.DismissRequested += DismissPreview;
        // 窗口被别人真关掉（关闭主窗口、系统关窗、以后可能的快捷键）时，
        // 字段要跟着置空，否则下次点按钮会在一个已关闭的窗口上 Show()，直接抛异常。
        // 用 ReferenceEquals 挡一下：旧的 Closed 不该把刚建好的新实例清掉。
        pip.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_pip, pip)) return;
            _pip = null;
            SetPipState(false);
        };
        _pip = pip;
        return pip;
    }

    private void DropPip()
    {
        var pip = _pip;
        _pip = null;
        if (pip is null) return;
        SetPipState(false);

        try
        {
            pip.Close();
        }
        catch (Exception ex)
        {
            App.Log("丢弃画中画窗口失败：" + ex.Message);
        }
    }

    /// <summary>托盘单击 / 菜单「打开主界面」：从托盘（或专注模式）回到主界面。</summary>
    private void RestoreFromTray()
    {
        BackgroundLog.Write("托盘点击 · 回到主界面");
        ExitFocusMode();
    }

    /// <summary>托盘菜单「退出」：这是明确要退，不再问。</summary>
    /// <summary>
    /// 托盘菜单里点「退出」= 全退：注销分身（子会话、agent 一起停）再关控制台，
    /// 不放着一个看不见的后台服务继续跑。
    /// </summary>
    private void QuitFromTray()
    {
        BackgroundLog.Write("托盘菜单 · 点了退出（注销分身并关控制台）");
        _askingClose = true;
        Dispatcher.InvokeAsync(async () =>
        {
            _timer.Stop();
            App.Exiting = true;
            if (await ShutdownAgentAsync("正在注销分身…"))
            {
                _askingClose = false;
                _forceClose = true;
                _timer.Stop();
                if (_pip is not null)
                {
                    _pip.Close();
                    _pip = null;
                }

                Close();
            }
        });
    }

    /// <summary>把控制台收进托盘：任务栏、屏幕都腾出来，后台照跑，操作不打断。</summary>
    private void HideToTray(string note)
    {
        _surfaceGeneration++;
        BackgroundLog.Write("收进托盘 · " + note);

        Hide();
        ActionText.Text = note;

        if (!_trayBalloonShown)
        {
            _trayBalloonShown = true;
            _tray?.Balloon("AgentDesk 还在跑", "单击右下角托盘图标回来（图标可能收在 ∧ 里）；右键可以退出。");
        }

        // 窗口收起来了，顺手把托管堆和闲置工作集还回去。
        // 只做一次、且只在收托盘时做：主界面又看不见，几百毫秒的停顿无感。
        TrimMemory();

        // 设置里开了「收进托盘 60 秒后释放画面」：待够一分钟就把 mstscax 整个丢掉。
        // agent 在子会话里干活不依赖这块画面缓冲，后台照跑；回来时重连一次就行。
        if (App.Settings.ReleaseSurfaceOnTray && _surface is { IsConnected: true })
        {
            ScheduleTrayRelease();
        }
    }

    /// <summary>60 秒后释放画面。期间回到主界面就取消。</summary>
    private void ScheduleTrayRelease()
    {
        if (_trayReleaseTimer is null)
        {
            _trayReleaseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            _trayReleaseTimer.Tick += (_, _) =>
            {
                _trayReleaseTimer!.Stop();
                ReleaseSurfaceForTray();
            };
        }

        _trayReleaseTimer.Stop();
        _trayReleaseTimer.Start();
        App.Log("已在托盘待命：60 秒后释放画面");
    }

    private void CancelTrayRelease()
    {
        if (_trayReleaseTimer is { IsEnabled: true })
        {
            _trayReleaseTimer.Stop();
            App.Log("回到主界面，取消释放画面");
        }
    }

    /// <summary>
    /// 把画面控件整个丢掉，只留托盘。
    /// 复用 RebuildSurface 那套归零动作：_connectRequested / _deskApplied 必须清掉，
    /// 否则回来时以为还连着、不重连，界面就是一块空白。
    /// </summary>
    private void ReleaseSurfaceForTray()
    {
        if (_surface is null)
        {
            return;
        }

        var before = 0L;
        try { before = Process.GetCurrentProcess().PrivateMemorySize64; } catch { }

        var old = _surface;
        _surface = null;
        try
        {
            SurfaceSlot.Children.Remove(old.Host);
            old.Dispose();
        }
        catch (Exception ex)
        {
            App.Log("释放画面失败：" + ex.Message);
        }

        _connectRequested = false;
        _surfaceGeneration++;
        _deskApplied = false;
        _lastConnectAttempt = DateTime.MinValue;
        _displayModeDirty = true;
        _displayLayoutDirty = true;
        _surfaceReleased = true;

        TrimMemory();

        try
        {
            var after = Process.GetCurrentProcess().PrivateMemorySize64;
            App.Log($"收托盘满 60 秒，已释放画面：Private {before / 1048576} MB → {after / 1048576} MB");
        }
        catch
        {
            App.Log("收托盘满 60 秒，已释放画面");
        }
    }

    private void TrimMemory()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsVisible && _pip?.IsVisible != true && !_forceClose)
                StandbyMemory.Release(App.Log);
        }), DispatcherPriority.ApplicationIdle);
    }

    private static class NativeMemory
    {
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int cmd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        public static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);
    }

    /// <summary>
    /// 第二次启动被拦下时，把已有窗口从「收在托盘 / 最小化 / 被别的窗口挡着」拉回前台。
    /// </summary>
    /// <summary>
    /// 后台常驻（登录时由计划任务带 <c>--background</c> 拉起）：窗口搬到屏幕外、托盘留个图标，
    /// 后台服务先起来但先不建会话——agent 第一条命令到了再按需建，省得白占那个唯一的子会话名额。
    /// </summary>
    internal async void EnterBackgroundMode()
    {
        _backgroundMode = true;
        BackgroundLog.Write("进入后台常驻 · 窗口摆到屏幕外，只留托盘");

        // Show() 之后窗口还没被摆位，Left/Top 可能是 NaN——那样记下来的是个空值，
        // 回头叫回窗口就只能算出个离屏坐标（实测停在 -21845）。这里按工作区居中兜个底。
        var area = DpiGuard.PrimaryWorkAreaDip();
        var width = double.IsNaN(Width) || Width <= 0 ? (ActualWidth > 0 ? ActualWidth : 1300) : Width;
        var height = double.IsNaN(Height) || Height <= 0 ? (ActualHeight > 0 ? ActualHeight : 830) : Height;
        // 后台常驻时 App 会在 Show 之前就把窗口摆到 -32000，所以「已经在屏幕外」也要按工作区居中算，
        // 否则回头点托盘叫回来，窗口会停在一个看不见的地方。
        _backgroundLeft = double.IsNaN(Left) || Left < -30000 ? area.Left + Math.Max(0, (area.Width - width) / 2) : Left;
        _backgroundTop = double.IsNaN(Top) || Top < -30000 ? area.Top + Math.Max(0, (area.Height - height) / 2) : Top;

        MoveOffscreen("后台常驻：agent 随时可用");
        _tray?.SetStatus("后台常驻", "等 agent 的命令");
        App.Log($"后台常驻模式：不显示主窗口，会话按需创建（记下位置 {_backgroundLeft:F0},{_backgroundTop:F0}）");

        if (!_elevated)
        {
            App.Log("后台常驻：当前没有管理员权限，后台服务拉不起来，等用户打开窗口再提权");
            return;
        }

        try
        {
            if (await Task.Run(IpcClient.IsHostRunning))
            {
                return;
            }

            await StartHostAsync();
        }
        catch (Exception ex)
        {
            App.Log("后台常驻：拉起后台服务失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 护栏在上一次启动里拦下了一个误启动的副本：事情已经处理完，不需要任何操作，
    /// 所以在底部状态条留一句就够，不弹模态框——弹了反而像出了故障。
    /// </summary>
    internal void ShowGuardNotice()
    {
        ActionText.Text = "已自动拦下一次误启动，不影响使用";
    }

    /// <summary>把窗口挪到屏幕外：看着像关了，其实布局和画面连接都还在。</summary>
    private void MoveOffscreen(string note)
    {
        // 后台常驻接管了"屏幕外"这件事：之前若在专注模式，标记和坐标都交给后台那套管，
        // 不然后面「回到主界面」会按专注模式记下的旧坐标往回摆。
        _pipOffscreen = false;
        ShowInTaskbar = false;
        Left = -32000;
        Top = -32000;
        ActionText.Text = note;
    }

    /// <summary>从后台回到人眼前：任务栏图标回来，窗口挪回原来的位置（每次都算一遍，幂等）。</summary>
    private void RestoreFromBackground()
    {
        if (!_backgroundMode)
        {
            return;
        }

        ShowInTaskbar = true;
        var area = DpiGuard.PrimaryWorkAreaDip();
        var width = double.IsNaN(Width) || Width <= 0 ? (ActualWidth > 0 ? ActualWidth : 1300) : Width;
        var height = double.IsNaN(Height) || Height <= 0 ? (ActualHeight > 0 ? ActualHeight : 830) : Height;
        var left = double.IsNaN(_backgroundLeft) ? area.Left + Math.Max(0, (area.Width - width) / 2) : _backgroundLeft;
        var top = double.IsNaN(_backgroundTop) ? area.Top + Math.Max(0, (area.Height - height) / 2) : _backgroundTop;

        // 分辨率变小过也不至于跑到屏幕外：夹回工作区。
        left = Math.Min(Math.Max(left, area.Left), Math.Max(area.Left, area.Right - width));
        top = Math.Min(Math.Max(top, area.Top), Math.Max(area.Top, area.Bottom - height));

        if (Math.Abs(Left - left) > 0.5 || Math.Abs(Top - top) > 0.5)
        {
            Left = left;
            Top = top;
        }
    }

    private void BringToFront()
    {
        try
        {
            // 专注模式把窗口挪去了屏幕外：托盘唤起前先挪回来，不然人眼前还是什么都没有。
            RestoreFromPipOffscreen();
            RestoreFromBackground();
            if (!IsVisible)
            {
                Show();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            ShowInTaskbar = true;
            Activate();
            Topmost = true;
            Topmost = false;

            // Activate 在别的进程正占着前台时会被系统忽略，补一记 Win32 的强制置前。
            // 另外顺手处理"窗口被 Win32 藏起来"这种 WPF 自己不知道的形态：Show() 只管 WPF 那一层。
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                if (!NativeMemory.IsWindowVisible(handle))
                {
                    NativeMemory.ShowWindow(handle, 5); // SW_SHOW
                }

                if (NativeMemory.IsIconic(handle))
                {
                    NativeMemory.ShowWindow(handle, 9); // SW_RESTORE
                }

                NativeMemory.SetForegroundWindow(handle);
            }

            CancelTrayRelease();
        }
        catch (Exception ex)
        {
            App.Log("亮窗口失败：" + ex.Message);
        }
    }

    /// <summary>从小窗回到主界面：先亮主窗口，再收掉小窗（顺序反了会闪一下桌面）。</summary>
    private void ExitFocusMode()
    {
        // 回来了就别再释放画面。
        CancelTrayRelease();

        // 专注模式把窗口挪到了屏幕外：先挪回来（画面连接一直都在，不用重连）。
        RestoreFromPipOffscreen();

        RestoreFromBackground();

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;

        DismissPreview();
        ActionText.Text = "已回到主界面";

        // 从托盘打开只恢复界面。先问 Host，避免用上次的 Running 或尚未初始化的状态建会话。
        _surfaceReleased = false;
        UpdateSurfaceLayout();
        QueueSettle();
        _ = PollAsync();
    }

    private void SetPipState(bool on)
    {
        // 入口只在标题栏那一个按钮上，菜单里的重复项已经删了。
        PipButton.Appearance = on
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Transparent;

        // 小窗里画面整体缩小，指示圈跟着放大一档，不然"agent 在点哪儿"就看不见了。
        // 发不出去（会话没起、后台服务不在）也无所谓，这只是观感。
        if (_lastStatus?.State != "Running" || !_hostOnline)
        {
            _pipPointerSize = false;
            return;
        }

        if (_pipPointerSize != on)
        {
            _pipPointerSize = on;
            var size = on ? PipPointerSize : NormalPointerSize;
            _ = Task.Run(() =>
            {
                try { new IpcClient().Send<ResponseDto>(Commands.Pointer, new { size }); }
                catch { /* 后台服务不在，下次画中画切换会再发 */ }
            });
        }
    }

    /// <summary>指示圈在普通窗口里的直径（子会话桌面像素）。</summary>
    private const int NormalPointerSize = 80;

    /// <summary>画中画小窗里的直径：画面大约缩到一半，圈也得粗一点才看得见。</summary>
    private const int PipPointerSize = 136;

    /// <summary>上次是按哪一档发的，避免每次界面刷新都发一遍同样的命令。</summary>
    private bool? _pipPointerSize;
}
