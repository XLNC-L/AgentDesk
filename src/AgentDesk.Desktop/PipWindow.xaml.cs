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
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    /// <summary>小窗是「专注模式」的唯一出口：点 ×、点恢复、双击画面，都走这里回主界面。</summary>
    public event Action? RestoreRequested;

    /// <summary>收起时把抓帧也停掉，别在后台空转。</summary>
    public void RefreshPause()
    {
        _timer.Stop();
    }

    public void ShowAgain()
    {
        Show();
        Activate();
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }

        PlaceBottomRightIfOffScreen();
    }

    /// <summary>主窗口轮询到的状态顺手同步过来：谁在操作、会话还在不在。</summary>
    public void UpdateStatus(StatusDto? status)
    {
        if (status is null)
        {
            SetLine("后台服务没在响应", "#FFCD4642");
            return;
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
        if (_busy)
        {
            return;
        }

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

            if (!File.Exists(_framePath))
            {
                return;
            }

            // 先整个读进内存再解码：Agent 那边可能正在写同一张图，直接给路径会被占用。
            var bytes = await Task.Run(() => File.ReadAllBytes(_framePath));
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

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
            Placeholder.Text = Shorten(ex.Message) ?? "画面读不出来";
            Placeholder.Visibility = Visibility.Visible;
        }
        finally
        {
            _busy = false;
        }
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
