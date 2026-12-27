using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentDesk.Core.Contract;

namespace AgentDesk.Desktop;

/// <summary>
/// 画中画：一个置顶的小窗，主窗口最小化也看得见，随时知道 agent 在子会话里干什么。
/// <para>
/// 画面用 Agent 抓帧（约 2 fps）而不是另开一条 RDP —— 同一个子会话只允许一条 RDP 连接，
/// 开第二条会把主窗口的画面踢掉。固定覆盖同一张 jpg，不攒垃圾。
/// </para>
/// </summary>
public partial class PipWindow : Window
{
    private const int FrameIntervalMs = 550;

    private readonly DispatcherTimer _timer;
    private readonly string _framePath;
    private readonly IpcClient _client = new() { ClientName = IpcClient.ConsoleClient };
    private bool _busy;
    private bool _loadedOnce;
    private bool _canCapture;
    private int _generation;
    private readonly Window? _main;

    public PipWindow(Window? main)
    {
        InitializeComponent();
        _main = main;

        _framePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AgentDesk", "shots", "pip.jpg");

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FrameIntervalMs) };
        _timer.Tick += async (_, _) => await RefreshAsync();

        PlaceBottomRight();

        Closed += (_, _) => RefreshPause();
    }

    /// <summary>点恢复、双击画面回主界面，点 × 只收起小窗。</summary>
    public event Action? RestoreRequested;
    public event Action? DismissRequested;

    private void OnDismissClick(object sender, RoutedEventArgs e) => DismissRequested?.Invoke();

    /// <summary>收起时把抓帧也停掉，别在后台空转。</summary>
    public void RefreshPause()
    {
        _timer.Stop();
        _generation++;
        _canCapture = false;
        _loadedOnce = false;
        Frame.Source = null;
        if (!_busy) DeleteFrame();
        Placeholder.Text = "正在启动分身…";
        Placeholder.Visibility = Visibility.Visible;
    }

    public void ShowAgain(bool activate = true)
    {
        ShowActivated = activate;
        if (!IsVisible)
        {
            Show();
        }

        // 两个都实测过：窗口状态明明可见、坐标也在屏内，人却看不见。
        // 一是首帧合成被 DWM 吞掉（Show 完立刻 Activate，布局还没跑完）；
        // 二是被别的置顶窗口压到后面（Windows 的置顶是"最后设置的那个在上"）。
        // 抖动一次 Topmost 能强制重新参与 Z 序合成，比只调 Activate 可靠。
        Topmost = false;
        Topmost = true;

        if (activate)
        {
            Activate();
        }

        PlaceBottomRightIfOffScreen();

        // 这个窗口以前出过"任务视图里有、屏幕上看不见"的问题：位置、可见性、DWM 遮蔽全都正常，
        // 但 WPF 走 AllowsTransparency 提交的分层位图是全透明的。现在已改成普通不透明窗口。
        // 再出问题先看这行日志里的坐标是不是落在屏幕外。
        App.Log($"画中画已显示：{Left},{Top} {ActualWidth}x{ActualHeight} 可见={IsVisible} 激活={IsActive}");

        // 首帧真正布局完再校正一次：Show 的瞬间 ActualWidth 还是 0，
        // 这时候算出来的位置虽然是常量 480/300，但控件层可能尚未挂上，
        // 留一次延迟校正兜底。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            PlaceBottomRightIfOffScreen();
            App.Log($"画中画布局后：{Left},{Top} {ActualWidth}x{ActualHeight} 状态={WindowState} 置顶={Topmost}");
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>主窗口轮询到的状态顺手同步过来：谁在操作、会话还在不在。</summary>
    public void UpdateStatus(StatusDto? status)
    {
        if (status is not { State: "Running", ChildSessionId: > 0 })
        {
            if (_canCapture || _timer.IsEnabled || _loadedOnce) RefreshPause();
            var line = status?.State switch
            {
                null => "后台服务未运行",
                "Failed" => "分身连接失败，请查看控制台",
                "LoggingOff" => "分身正在注销…",
                "LoggedOff" => "分身已注销",
                "Idle" when status.ChildSessionId > 0 => "分身已断开，等待重新连接",
                "Idle" => "后台待命，等待 Agent 操作",
                _ => "正在启动分身…"
            };
            Placeholder.Text = line;
            Placeholder.Visibility = Visibility.Visible;
            SetLine(line, "#FFE0A02A");
            return;
        }

        _canCapture = true;
        if (!_timer.IsEnabled)
        {
            _timer.Start();
            _ = RefreshAsync();
        }

        if (status.WatchMode)
        {
            SetLine("观看模式 · " + Describe(status), "#FFE0A02A");
            return;
        }

        if (status.Owner == "human")
        {
            var left = status.OwnerUntilUnixMs > 0
                ? Math.Max(0, (status.OwnerUntilUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000)
                : 0;
            SetLine($"人在操作 · 还剩 {left} 秒交回", "#FF60CDFF");
            return;
        }

        var ok = status.State is "Running";
        SetLine(Describe(status), ok ? "#FF4CAF50" : "#FFE0A02A");
    }

    private static string Describe(StatusDto status)
    {
        var who = string.IsNullOrWhiteSpace(status.ClientName) ? "空闲" : status.ClientName;
        // 画中画自己每 550 ms 抓一帧，别让这条自己的抓帧把「谁在操作」盖掉。
        if (status.LastAction is "agentCapture" or "capture")
        {
            return who;
        }

        var what = CommandText.Describe(status.LastAction);
        if (what is "空闲")
        {
            return who;
        }

        return string.IsNullOrWhiteSpace(status.ClientName) ? what : who + " · " + what;
    }

    private void SetLine(string text, string color)
    {
        PipText.Text = text;
        try
        {
            PipDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        }
        catch (FormatException)
        {
            // 颜色写错不影响文字。
        }
    }

    private async Task RefreshAsync()
    {
        if (_busy || !_canCapture || !IsVisible)
        {
            return;
        }

        var generation = _generation;
        _busy = true;
        try
        {
            var raw = await Task.Run(() =>
            {
                try
                {
                    return _client.SendRaw(Commands.AgentCapture, new { path = _framePath, maxWidth = 640 });
                }
                catch (Exception ex)
                {
                    return "{\"ok\":false,\"message\":\"" + ex.Message.Replace("\"", "'") + "\"}";
                }
            });

            if (generation != _generation) return;
            string? message = null;
            var ok = true;
            try
            {
                using var document = JsonDocument.Parse(raw);
                ok = !(document.RootElement.TryGetProperty("ok", out var okValue)
                       && okValue.ValueKind == JsonValueKind.False);
                if (!ok && document.RootElement.TryGetProperty("message", out var messageValue))
                {
                    message = messageValue.GetString();
                }
            }
            catch (JsonException)
            {
                ok = false;
            }

            if (!ok)
            {
                if (!_loadedOnce)
                {
                    Placeholder.Text = Shorten(message) ?? "画面还没接上";
                    Placeholder.Visibility = Visibility.Visible;
                }

                return;
            }

            // 文件读取、WIC 解码与像素转换都在后台完成，只把冻结后的位图交给 UI。
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(_framePath);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            });
            if (generation != _generation || !_canCapture || !IsVisible) return;
            Frame.Source = bitmap;
            Placeholder.Visibility = Visibility.Collapsed;
            _loadedOnce = true;
        }
        catch (IOException)
        {
            // 抓帧文件正好被写，等下一拍。
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            Placeholder.Text = Shorten(ex.Message) ?? "画面读不出来";
            Placeholder.Visibility = Visibility.Visible;
        }
        finally
        {
            _busy = false;
            if (!_canCapture) DeleteFrame();
        }
    }

    private void DeleteFrame()
    {
        try { File.Delete(_framePath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? Shorten(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Length <= 60 ? text : text[..60] + "…";
    }

    private void ApplySize()
    {
        // 尺寸固定 480×300（XAML 里写死），不做档位切换。
    }

    private void PlaceBottomRight()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 24;
        Top = area.Bottom - Height - 24;
    }

    private void PlaceBottomRightIfOffScreen()
    {
        var area = SystemParameters.WorkArea;
        var off = Left < area.Left - 40 || Top < area.Top - 40
                  || Left > area.Right - 80 || Top > area.Bottom - 80;
        if (off || double.IsNaN(Left) || double.IsNaN(Top))
        {
            PlaceBottomRight();
        }
    }

    private void OnDragAreaMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            // 双击画面：直接回主界面。
            RestoreRequested?.Invoke();
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        RestoreRequested?.Invoke();
    }

    /// <summary>鼠标进来压一层暗色并露出「恢复」，离开就散掉。遮罩本身不吃鼠标，拖动照旧。</summary>
    private void OnShellMouseEnter(object sender, MouseEventArgs e) => ShowHover(true);

    private void OnShellMouseLeave(object sender, MouseEventArgs e) => ShowHover(false);

    private void ShowHover(bool on)
    {
        if (on)
        {
            HoverVeil.Visibility = Visibility.Visible;
            RestoreButton.Visibility = Visibility.Visible;
        }

        var fade = new System.Windows.Media.Animation.DoubleAnimation(
            on ? 1d : 0d, TimeSpan.FromMilliseconds(on ? 110 : 160))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
            },
        };

        if (!on)
        {
            // 淡出跑完再真正藏起来，否则会「啪」一下消失；
            // 中途鼠标又进来时 Opacity 已被新动画接管，这里就不该再藏。
            fade.Completed += (_, _) =>
            {
                if (RestoreButton.Opacity <= 0.01)
                {
                    HoverVeil.Visibility = Visibility.Collapsed;
                    RestoreButton.Visibility = Visibility.Collapsed;
                }
            };
        }

        HoverVeil.BeginAnimation(UIElement.OpacityProperty, fade);
        RestoreButton.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}
