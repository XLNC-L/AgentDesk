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
    private static readonly int[] Widths = [360, 480, 640];

    private readonly DispatcherTimer _timer;
    private readonly string _framePath;
    private readonly IpcClient _client = new() { ClientName = IpcClient.ConsoleClient };
    private bool _busy;
    private bool _loadedOnce;
    private int _sizeIndex = 1;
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

        ApplySize();
        PlaceBottomRight();
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    /// <summary>点 × 只是收起来，下次再点「画中画」立刻回来。</summary>
    public event Action? Dismissed;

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
        var width = Widths[Math.Clamp(_sizeIndex, 0, Widths.Length - 1)];
        Width = width;
        Height = width * 9 / 16 + 30;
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
            // 双击画面：把主窗口叫回来，省得去任务栏翻。
            _main?.Show();
            if (_main is not null)
            {
                _main.WindowState = WindowState.Normal;
                _main.Activate();
            }
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _timer.Stop();
        Dismissed?.Invoke();
    }
}
