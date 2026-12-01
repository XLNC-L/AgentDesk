using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentDesk.Core;
using AgentDesk.Core.Contract;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;

namespace AgentDesk.App;

/// <summary>
/// 控制台：只通过 IPC 指挥 Host，自身不提权。
/// <para>
/// 布局参考 BetterGI 的"桌面分身"窗口：自绘标题栏 + 中间画面区 + 居中的状态卡。
/// P2 第一步的预览走轮询 <c>agentCapture</c>，等最后一步再换 WGC 增量帧。
/// </para>
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>拖边框缩小的下限：再小标题栏四个按钮就会互相压住。</summary>
    private const double MinWidth = 900;
    private const double MinHeight = 620;

    /// <summary>画中画小窗的固定尺寸（DIP，16:9）。</summary>
    private const double PipWidth = 512;
    private const double PipHeight = 288;

    /// <summary>
    /// 对话框正文的宽度。ContentDialog 默认最大宽度 548，扣掉两侧各 24 的内边距只剩 500，
    /// 正文一旦写死 520 就会被裁掉右边一截（长句正好断在"配置单元"这种地方最难看）。
    /// 452 是实测能完整放下的值，宽度交给对话框自己收。
    /// </summary>
    private const double DialogBodyWidth = 452;

    private const int GwlpWndProc = -4;
    private const int WmGetMinMaxInfo = 0x0024;

    /// <summary>画面进程发回来的：用户在画中画里点了「恢复原样」。</summary>
    private const int WmAppRestore = 0x8000 + 4;

    private readonly IpcClient _client = new();
    private readonly DispatcherTimer _probe = new();
    private readonly DispatcherTimer _follow = new();
    private readonly NativeSurface _surface = new();

    private WindowProc? _windowProc;
    private IntPtr _previousProc;

    private bool _previewing;
    private bool _surfaceVisible;

    /// <summary>有模态弹框挂着。弹框期间不让后台探查把画面又拉回来盖住弹框。</summary>
    private bool _dialogOpen;
    private RectInt _lastBounds;
    private int _desktopWidth = 2560;
    private int _desktopHeight = 1440;

    private bool _watchMode;
    private bool _pip;
    private bool _hostMissing;
    private bool _userPaused;
    private bool _suppressSink;
    private long _lastMoveTick;
    private StatusDto? _status;
    private AgentStatusDto? _agent;

    public MainWindow()
    {
        InitializeComponent();
        SetupTitleBar();
        AppWindow.Closing += OnAppWindowClosing;
        SetupBackdrop();
        SetupMinSize();
        AppWindow.Resize(new SizeInt32(1200, 760));
        LoadUiSettings();

        // 画面走原生 RDP 控件（画面进程），控制台这边只留一个 3 秒状态探查。
        Closed += (_, _) => { _probe.Stop(); _follow.Stop(); _surface.Stop(); };

        // 画面窗口是独立顶层窗口，拖动/缩放控制台时得自己跟上去。120ms 够跟手也不费 CPU。
        _follow.Interval = TimeSpan.FromMilliseconds(120);
        _follow.Tick += (_, _) =>
        {
            if (!_surface.IsRunning || !_surfaceVisible || _pip)
            {
                return;
            }

            var bounds = SurfaceBounds();
            if (bounds != _lastBounds)
            {
                _lastBounds = bounds;
                _surface.SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            }
        };
        Activated += (_, _) => EnsureKeyboardFocus();

        // 会话就绪后自动出画面：不用再手动点"开始预览"。用户自己按暂停的，不抢回来。
        _probe.Interval = TimeSpan.FromSeconds(3);
        _probe.Tick += OnProbeTick;
        _probe.Start();

        _ = LoadAsync();
    }

    /// <summary>控制台自己的调试日志，App 没有别的落盘渠道。</summary>
    private static void WriteDebug(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentDesk",
                "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "app.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine);
        }
        catch
        {
            // 日志失败不影响功能。
        }
    }

    /// <summary>标题栏自绘：拖动区域交给 AppTitleBar，控件自己保持可点击。</summary>
    private void SetupTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
    }

    // ---- 关窗前必须处理掉子会话 ----

    private bool _exitConfirmed;

    /// <summary>
    /// 点 X 先拦下来。子会话"断开"不等于"注销"：直接关掉控制台，会话会作为
    /// 断开但未注销的会话留在后台，继续占着本用户的配置单元（NTUSER.DAT），
    /// 下次本地登录就可能撞配置锁——explorer 起不来，只剩壁纸和应用，任务栏、
    /// 图标、右键菜单全没（就是昨晚那个样子）。
    /// </summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exitConfirmed)
        {
            return;                     // 第二趟：确认过了，放行
        }

        args.Cancel = true;             // 一律先拦，问清楚再走
        DispatcherQueue.TryEnqueue(async () => await ConfirmExitAsync());
    }

    private async Task ConfirmExitAsync()
    {
        try
        {
            var sessionId = 0;
            try
            {
                var status = await Task.Run(() => _client.Send<StatusDto>(Commands.Status));
                sessionId = status.ChildSessionId;
            }
            catch (Exception)
            {
                // 后台服务问不到，下面还有 WTS 兜底。
            }

            if (sessionId <= 0)
            {
                // 后台服务问不到，退回标记文件：只有"我们自己建的"那个会话号才认领，
                // 其他会话（例如 GameViewer 断开留下的桌面）不关我们的事。
                var marked = ChildSessionMarker.Read();
                var alive = marked != 0 && WtsSessions.OtherSessionsOfCurrentUser().Contains((int)marked);
                if (!alive)
                {
                    ExitNow();          // 没有子会话也没有残留，直接走
                    return;
                }

                sessionId = (int)marked;
                var warn = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = "还有会话挂在后台",
                    PrimaryButtonText = "仍然退出",
                    CloseButtonText = "取消退出",
                    DefaultButton = ContentDialogButton.Close,
                    Content = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Width = DialogBodyWidth,
                        Text =
                            $"后台服务已经不在，但它建的会话 {sessionId} 还挂着（断开不等于注销）。\n\n"
                            + "现在退出，它会继续占着配置单元（NTUSER.DAT），下次本地登录可能撞上配置锁："
                            + "explorer.exe 起不来，桌面只剩壁纸，任务栏、图标、右键菜单全没。\n\n"
                            + "建议取消退出，重新打开一次 AgentDesk —— 它启动时会注销残留会话；"
                            + "确认会话没了再关窗。",
                    },
                };

                if (await ShowDialogAsync(warn) != ContentDialogResult.Primary)
                {
                    ActionText.Text = "已取消退出，请重新打开 AgentDesk 处理残留会话。";
                }
                else
                {
                    ExitNow();
                }

                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "先注销子会话，再退出",
                PrimaryButtonText = "注销子会话并退出",
                SecondaryButtonText = "仍然直接退出",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Width = DialogBodyWidth,
                    Text =
                        $"子会话 {sessionId} 还在运行。直接关掉控制台不会注销它——"
                        + "它会变成「断开但未注销」的会话挂在后台，继续占住你这个用户的配置单元（NTUSER.DAT）。\n\n"
                        + "下次本地登录一旦撞上这把锁，桌面就只剩壁纸和能显示的应用：explorer.exe 起不来，"
                        + "任务栏、图标、右键菜单全部消失。\n\n"
                        + "建议先注销子会话，再退出。注销大约要 1–3 秒。",
                },
            };

            var result = await ShowDialogAsync(dialog);
            if (result == ContentDialogResult.None)
            {
                ActionText.Text = "已取消退出，子会话保持运行。";
                return;
            }

            if (result == ContentDialogResult.Primary && !await LogoffQuietlyAsync())
            {
                var again = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = "注销没有成功",
                    PrimaryButtonText = "仍然退出",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    Content = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Width = DialogBodyWidth,
                        Text = "子会话没能注销掉（后台服务拒绝或已失联）。现在退出，它可能仍挂在后台。\n\n"
                               + "更稳的做法是取消退出，回到控制中心菜单点一次「注销会话」，确认会话号变成 0 再关窗。",
                    },
                };

                if (await ShowDialogAsync(again) != ContentDialogResult.Primary)
                {
                    return;
                }
            }

            ExitNow();
        }
        catch (Exception exception)
        {
            WriteDebug("关窗确认流程异常：" + exception.Message);

            // 兜底：流程出错也不能把人锁在窗口里。
            ExitNow();
        }
    }

    /// <summary>注销子会话。成功（或本来就没有会话）返回 true。</summary>
    private async Task<bool> LogoffQuietlyAsync()
    {
        try
        {
            var response = await Task.Run(() => _client.Send<ResponseDto>(Commands.Logoff));
            if (response.Ok)
            {
                ActionText.Text = "子会话已注销，正在退出。";
                await Task.Delay(600);   // 让注销真的走完再关进程
                return true;
            }

            WriteDebug("注销子会话失败：" + response.Message);
            return false;
        }
        catch (Exception exception)
        {
            WriteDebug("注销子会话异常：" + exception.Message);
            return false;
        }
    }

    private void ExitNow()
    {
        _exitConfirmed = true;
        Close();
    }

    /// <summary>
    /// 拖边框缩小窗口时的下限（WM_GETMINMAXINFO）。没有它，被拖到很窄时标题栏按钮会互相压住。
    /// </summary>
    private void SetupMinSize()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _windowProc = ClampWindowProc;   // 必须由字段持有：委托被 GC 后窗口过程会变成野指针
            _previousProc = SetWindowLongPtrW(hwnd, GwlpWndProc, Marshal.GetFunctionPointerForDelegate(_windowProc));
            WriteDebug($"最小尺寸限制已挂上（{MinWidth}×{MinHeight} DIP），oldProc=0x{_previousProc.ToInt64():X}");
        }
        catch (Exception exception)
        {
            WriteDebug("挂最小尺寸限制失败：" + exception.Message);
        }
    }

    private IntPtr ClampWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam)
    {
        // 画中画把控制台藏起来了，用户只能从那扇小窗上按「恢复原样」回来。
        if (message == WmAppRestore)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_pip)
                {
                    OnCompactClick(this, new RoutedEventArgs());
                }
            });

            return IntPtr.Zero;
        }

        // 拖动窗口：画面是另一个顶层窗口，系统不会带着它走。等 120ms 定时器来对齐的话，
        // 看到的就是"画面留在原地、跟着边框慢慢挪"。这里在窗口真正移动之前就用消息里的目标
        // 矩形把画面同步搬过去，一帧都不落后。
        switch (message)
        {
            case WmEnterSizeMove:
                BeginMoveFollow(hwnd);
                break;
            case WmMoving:
                FollowMove(lParam);
                break;
            case WmExitSizeMove:
                EndMoveFollow();
                break;
        }

        var result = CallWindowProcW(_previousProc, hwnd, message, wParam, lParam);
        if (message != WmGetMinMaxInfo || lParam == IntPtr.Zero)
        {
            return result;
        }

        try
        {
            var dpi = GetDpiForWindow(hwnd);
            var scale = dpi <= 0 ? 1.0 : dpi / 96.0;
            var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            info.MinTrackSize.X = (int)Math.Round(MinWidth * scale);
            info.MinTrackSize.Y = (int)Math.Round(MinHeight * scale);
            Marshal.StructureToPtr(info, lParam, false);
        }
        catch (Exception)
        {
            // 窗口消息里不能抛异常。
        }

        return result;
    }

    /// <summary>拖动开始时记下"窗口在哪、画面在哪"，后面全靠这两个锚点平移，不累积误差。</summary>
    private void BeginMoveFollow(IntPtr hwnd)
    {
        try
        {
            _moveAnchor = true;
            _moveAnchorWindow = GetWindowRect(hwnd);
            _moveAnchorSurface = _lastBounds;
            _moveFollowed = 0;
        }
        catch (Exception)
        {
            _moveAnchor = false;
        }
    }

    /// <summary>WM_MOVING 的 lParam 就是拖动后的窗口矩形：按它的位移把画面同步搬过去。</summary>
    private void FollowMove(IntPtr lParam)
    {
        if (!_moveAnchor || !_surface.IsRunning || !_surfaceVisible || _pip || lParam == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var target = Marshal.PtrToStructure<NativeRect>(lParam);
            var dx = target.Left - _moveAnchorWindow.X;
            var dy = target.Top - _moveAnchorWindow.Y;
            _surface.MoveNow(
                _moveAnchorSurface.X + dx,
                _moveAnchorSurface.Y + dy,
                _moveAnchorSurface.Width,
                _moveAnchorSurface.Height);
            _lastBounds = new RectInt(
                _moveAnchorSurface.X + dx,
                _moveAnchorSurface.Y + dy,
                _moveAnchorSurface.Width,
                _moveAnchorSurface.Height);
            _moveFollowed++;
        }
        catch (Exception)
        {
            // 窗口消息里不能抛异常。
        }
    }

    /// <summary>松手后按布局再精确对一次，拖动中挪过的位置可能有 1px 级别的差。</summary>
    private void EndMoveFollow()
    {
        var moved = _moveFollowed;
        _moveAnchor = false;
        if (!_surface.IsRunning || !_surfaceVisible || _pip)
        {
            return;
        }

        try
        {
            var bounds = SurfaceBounds();
            _lastBounds = bounds;
            _surface.SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            if (moved > 0)
            {
                WriteDebug($"拖动结束：画面跟随 {moved} 步，最终 rect={bounds.X},{bounds.Y} {bounds.Width}x{bounds.Height}");
            }
        }
        catch (Exception)
        {
            // 布局还没算完就下一帧再说。
        }
    }

    /// <summary>Mica 背景；系统不支持时退回纯色，不至于变成透明乱码。</summary>
    private void SetupBackdrop()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch (Exception)
        {
            RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await RefreshStatusAsync();
    }

    /// <summary>状态卡上的主按钮：后台服务没起来时先拉服务，起来了才轮到预览开关。</summary>
    private async void OnCardPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (_hostMissing)
        {
            LaunchHost();
            await WaitForHostAsync();
            return;
        }

        OnTogglePreviewClick(sender, e);
    }

    private async void OnLaunchHostClick(object sender, RoutedEventArgs e)
    {
        LaunchHost();
        await WaitForHostAsync();
    }

    /// <summary>
    /// 拉起 Host 之后轮询等它起来（UAC + 建会话大约 10 秒），期间把进度写在提示行，
    /// 起来就自动刷新状态并开始预览——否则卡片会一直停在"后台服务未运行"。
    /// </summary>
    private async Task WaitForHostAsync()
    {
        var up = false;
        for (var second = 2; second <= 60; second += 2)
        {
            await Task.Delay(2000);
            if (!IpcClient.IsHostRunning())
            {
                ActionText.Text = $"等待后台服务启动…（{second} s）";
                continue;
            }

            up = true;
            break;
        }

        if (!up)
        {
            ActionText.Text = "还没就绪：确认 UAC 里点了「是」，或看 %LOCALAPPDATA%\\AgentDesk\\logs\\host.log。";
            await RefreshStatusAsync();
            return;
        }

        await RefreshStatusAsync();
        ActionText.Text = "后台服务已启动，正在打开原生画面…";
        await StartPreviewAsync();
    }

    /// <summary>
    /// 拉起 Host。控制台自己已经是管理员了（app.manifest 要求），所以这里直接起，
    /// 不再走 ShellExecute 的 runas——否则每个会话都会再弹一次 UAC。
    /// 只有真的没提权时（被别的启动器硬拉起来的兜底路径）才用 runas 补一次。
    /// </summary>
    private void LaunchHost()
    {
        var host = HostExecutable();
        if (!File.Exists(host))
        {
            ActionText.Text = "找不到后台服务程序：" + host;
            return;
        }

        var elevated = Elevation.IsElevated();

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = host,
                WorkingDirectory = Path.GetDirectoryName(host),
                UseShellExecute = !elevated,
                Verb = elevated ? null : "runas",
            });
            ActionText.Text = elevated
                ? "后台服务已启动（继承管理员权限，不弹 UAC），约 10 秒后会话就绪。"
                : "已请求启动后台服务：在 UAC 弹窗里点「是」，约 10 秒后会话就绪。";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ActionText.Text = "UAC 被取消，后台服务没有启动。";
        }
    }

    /// <summary>先在控制台目录找 Host，再按仓库布局往上找（开发时两边各自有 bin 目录）。</summary>
    private static string HostExecutable()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "AgentDesk.Host.exe");
        if (File.Exists(beside))
        {
            return beside;
        }

        var directory = AppContext.BaseDirectory;
        for (var depth = 0; depth < 6; depth++)
        {
            directory = Path.GetFullPath(Path.Combine(directory, ".."));
            var candidate = Path.Combine(
                directory, "src", "AgentDesk.Host", "bin", "Release", "net8.0-windows", "AgentDesk.Host.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return beside;
    }

    private async void OnEnvironmentCheckClick(object sender, RoutedEventArgs e)
    {
        if (_hostMissing)
        {
            ActionText.Text = "先启动后台服务，环境自检要由提权端来查。";
            var tip = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "先启动后台服务",
                Content = "环境自检要读系统服务、注册表和子会话状态，这些都要管理员权限。"
                          + "点状态卡上的「启动后台服务（管理员）」，在 UAC 里点「是」之后再自检。",
                CloseButtonText = "知道了",
            };
            await ShowDialogAsync(tip);
            return;
        }

        try
        {
            await RunEnvironmentDialogAsync();
        }
        catch (Exception exception)
        {
            ActionText.Text = "环境自检失败：" + exception.Message;
        }
    }

    /// <summary>
    /// 环境自检对话框。先拿清单把 8 行摆出来（每行一个转圈），再一条一条真跑检查：
    /// 检查真跑完，那一行才从转圈变成勾/感叹号；修复同理，修的时候该行转圈，回来再变结果。
    /// </summary>
    private async Task RunEnvironmentDialogAsync()
    {
        IReadOnlyList<EnvironmentPlanItemDto> plan;
        try
        {
            plan = await Task.Run(() => _client.Send<List<EnvironmentPlanItemDto>>(Commands.EnvironmentPlan));
        }
        catch (Exception exception)
        {
            ActionText.Text = "环境自检失败：" + exception.Message;
            return;
        }

        var results = new Dictionary<string, EnvironmentItemDto?>(StringComparer.Ordinal);
        var rows = new Dictionary<string, EnvRowUi>(StringComparer.Ordinal);

        var list = new StackPanel { Spacing = 14, Width = DialogBodyWidth };

        var headline = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var rerun = new HyperlinkButton
        {
            Content = "重新自检",
            Padding = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = false,
        };

        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(headline, 0);
        header.Children.Add(headline);
        Grid.SetColumn(rerun, 1);
        header.Children.Add(rerun);
        list.Children.Add(header);

        foreach (var entry in plan)
        {
            results[entry.Id] = null;
            var row = CreateEnvironmentRow();
            rows[entry.Id] = row;
            list.Children.Add(row.Root);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "环境自检",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                Content = list,
                MaxHeight = 430,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                VerticalScrollMode = ScrollMode.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                Padding = new Thickness(0, 0, 12, 0),
            },
        };

        var checkedCount = 0;
        var failed = new HashSet<string>(StringComparer.Ordinal);
        void UpdateHeadline()
        {
            var problems = results.Values.Count(item => item is { Level: "warning" or "blocked" });
            var notices = results.Values.Count(item => item is { Level: "notice" });
            var finished = results.Values.Count(item => item is not null);

            if (failed.Count > 0)
            {
                headline.Text = problems > 0
                    ? $"{failed.Count} 项没查成，另有 {problems} 项需要注意。"
                    : $"{failed.Count} 项没查成（点「重新自检」重试）。";
                return;
            }

            if (finished < results.Count)
            {
                headline.Text = problems > 0
                    ? $"正在检查… {checkedCount}/{results.Count}，已发现 {problems} 项需要注意。"
                    : $"正在检查… {checkedCount}/{results.Count}";
                return;
            }

            headline.Text = problems > 0
                ? $"{problems} 项需要注意，其余正常。"
                : notices > 0
                    ? $"{results.Count} 项检查未见异常，其中 {notices} 项仅供参考。"
                    : $"{results.Count} 项检查全部正常。";
        }

        async Task<EnvironmentItemDto?> CheckOneAsync(EnvironmentPlanItemDto entry)
        {
            var row = rows[entry.Id];
            SetEnvironmentRowPending(row, entry.Title, "检查中…");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            EnvironmentItemDto? item = null;
            string? error = null;
            try
            {
                item = await Task.Run(() => _client.Send<EnvironmentItemDto>(
                    Commands.EnvironmentCheck, new { id = entry.Id }));
                if (string.IsNullOrEmpty(item?.Id) || string.IsNullOrEmpty(item.Level))
                {
                    error = "Host 返回了无法识别的结果。";
                    item = null;
                }
            }
            catch (Exception exception)
            {
                error = exception.Message;
            }

            // 检查本身只要几毫秒，转圈会一闪到看不清；这里只保证"看得见"的下限，
            // 转圈对应的是这一项真在跑，不是拿定时器凑进度。
            var rest = 130 - watch.ElapsedMilliseconds;
            if (rest > 0)
            {
                await Task.Delay((int)rest);
            }

            if (item is null)
            {
                failed.Add(entry.Id);
                SetEnvironmentRowFailed(row, entry.Title, error ?? "检查失败。");
            }
            else
            {
                failed.Remove(entry.Id);
                SetEnvironmentRowResult(row, item, OnFix(entry, row));
            }

            results[entry.Id] = item;
            checkedCount++;
            UpdateHeadline();
            return item;
        }

        Action OnFix(EnvironmentPlanItemDto entry, EnvRowUi row) => () => _ = FixAsync(entry, row);

        async Task FixAsync(EnvironmentPlanItemDto entry, EnvRowUi row)
        {
            row.Fix.IsEnabled = false;
            SetEnvironmentRowPending(row, entry.Title, "正在修复…");

            try
            {
                var response = await Task.Run(
                    () => _client.Send<ResponseDto>(Commands.EnvironmentFix, new { id = entry.Id }));
                if (!response.Ok)
                {
                    ActionText.Text = "修复失败：" + response.Message;
                    failed.Add(entry.Id);
                    SetEnvironmentRowFailed(row, entry.Title, "修复失败：" + response.Message);
                    results[entry.Id] = null;
                    UpdateHeadline();
                    return;
                }

                ActionText.Text = response.Message ?? "已修复。";
            }
            catch (Exception exception)
            {
                ActionText.Text = "修复失败：" + exception.Message;
                failed.Add(entry.Id);
                SetEnvironmentRowFailed(row, entry.Title, "修复失败：" + exception.Message);
                results[entry.Id] = null;
                UpdateHeadline();
                return;
            }

            // 修完必须再查一遍：勾是真的查出来的，不是修完就默认好了。
            checkedCount--;
            await CheckOneAsync(entry);
        }

        async Task RunAllAsync()
        {
            rerun.IsEnabled = false;
            checkedCount = 0;
            failed.Clear();
            foreach (var entry in plan)
            {
                results[entry.Id] = null;
                SetEnvironmentRowPending(rows[entry.Id], entry.Title, "检查中…");
            }

            UpdateHeadline();

            foreach (var entry in plan)
            {
                await CheckOneAsync(entry);
            }

            rerun.IsEnabled = true;
        }

        rerun.Click += (_, _) => _ = RunAllAsync();

        // 先把框显示出来，再开始跑检查；否则转圈还没画出来就已经查完了。
        var showTask = ShowDialogAsync(dialog);
        await Task.Delay(160);
        await RunAllAsync();
        await showTask;
    }

    /// <summary>一行自检结果的可更新部件：图标/转圈二选一、三行字、修复链接、错误行。</summary>
    private sealed class EnvRowUi
    {
        public StackPanel Root { get; init; } = null!;

        public FontIcon Icon { get; init; } = null!;

        public ProgressRing Ring { get; init; } = null!;

        public TextBlock Title { get; init; } = null!;

        public TextBlock Summary { get; init; } = null!;

        public TextBlock Detail { get; init; } = null!;

        public TextBlock Error { get; init; } = null!;

        public HyperlinkButton Fix { get; init; } = null!;

        /// <summary>当前挂在「修复」上的处理器；每换一次结果都要换掉，不然会累积。</summary>
        public RoutedEventHandler? FixHandler { get; set; }
    }

    private static EnvRowUi CreateEnvironmentRow()
    {
        var indent = new Thickness(22, 0, 0, 0);

        var icon = new FontIcon
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };

        var ring = new ProgressRing
        {
            IsActive = false,
            Width = 20,
            Height = 20,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // 图标和转圈占同一格，切换的是可见性，行高不会跳。
        var slot = new Grid { Width = 20, Height = 20 };
        slot.Children.Add(icon);
        slot.Children.Add(ring);

        var title = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(slot, 0);
        head.Children.Add(slot);
        Grid.SetColumn(title, 1);
        head.Children.Add(title);

        var summary = new TextBlock
        {
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            Width = DialogBodyWidth - 22,
            Margin = indent,
        };

        var detail = new TextBlock
        {
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            Width = DialogBodyWidth - 22,
            Margin = indent,
            Visibility = Visibility.Collapsed,
        };

        var error = new TextBlock
        {
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 205, 70, 66)),
            TextWrapping = TextWrapping.Wrap,
            Width = DialogBodyWidth - 22,
            Margin = indent,
            Visibility = Visibility.Collapsed,
        };

        var fix = new HyperlinkButton
        {
            Content = "修复",
            Padding = new Thickness(0, 2, 0, 0),
            Margin = indent,
            Visibility = Visibility.Collapsed,
        };

        var root = new StackPanel { Spacing = 4, Width = DialogBodyWidth };
        root.Children.Add(head);
        root.Children.Add(summary);
        root.Children.Add(detail);
        root.Children.Add(error);
        root.Children.Add(fix);

        return new EnvRowUi
        {
            Root = root,
            Icon = icon,
            Ring = ring,
            Title = title,
            Summary = summary,
            Detail = detail,
            Error = error,
            Fix = fix,
        };
    }

    private static void SetEnvironmentRowPending(EnvRowUi row, string title, string note)
    {
        row.Ring.IsActive = true;
        row.Ring.Visibility = Visibility.Visible;
        row.Icon.Visibility = Visibility.Collapsed;
        row.Title.Text = title;
        row.Summary.Text = note;
        row.Detail.Visibility = Visibility.Collapsed;
        row.Error.Visibility = Visibility.Collapsed;
        row.Fix.Visibility = Visibility.Collapsed;
    }

    private static void SetEnvironmentRowResult(EnvRowUi row, EnvironmentItemDto item, Action onFix)
    {
        row.Ring.IsActive = false;
        row.Ring.Visibility = Visibility.Collapsed;
        row.Icon.Glyph = GlyphFor(item.Level);
        row.Icon.Foreground = BrushFor(item.Level);
        row.Icon.Visibility = Visibility.Visible;
        row.Title.Text = item.Title;
        row.Summary.Text = item.Summary;
        row.Detail.Text = item.Detail;
        row.Detail.Visibility = Visibility.Visible;
        row.Error.Visibility = Visibility.Collapsed;

        row.Fix.Visibility = item.Fixable ? Visibility.Visible : Visibility.Collapsed;
        row.Fix.IsEnabled = true;
        row.Fix.Click -= row.FixHandler;
        row.FixHandler = (_, _) => onFix();
        row.Fix.Click += row.FixHandler;
    }

    private static void SetEnvironmentRowFailed(EnvRowUi row, string title, string message)
    {
        row.Ring.IsActive = false;
        row.Ring.Visibility = Visibility.Collapsed;
        row.Icon.Glyph = "\uEA39";
        row.Icon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 205, 70, 66));
        row.Icon.Visibility = Visibility.Visible;
        row.Title.Text = title;
        row.Summary.Text = "这一项没查成";
        row.Detail.Visibility = Visibility.Collapsed;
        row.Error.Text = message;
        row.Error.Visibility = Visibility.Visible;
        row.Fix.Visibility = Visibility.Collapsed;
    }

    private static string GlyphFor(string level) => level switch
    {
        "blocked" => "\uEA39",   // 错误
        "warning" => "\uE7BA",   // 警告
        "notice" => "\uE946",    // 信息
        _ => "\uE73E",           // 完成
    };

    private static SolidColorBrush BrushFor(string level) => level switch
    {
        "blocked" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 205, 70, 66)),
        "warning" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 224, 160, 42)),
        "notice" => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 120, 160, 220)),
        _ => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 76, 175, 80)),
    };

    private async void OnTogglePreviewClick(object sender, RoutedEventArgs e)
    {
        if (_previewing)
        {
            _previewing = false;
            _userPaused = true;
            HideSurface();
            SyncPreviewButtons();
            ShowOverlay(
                "预览已暂停",
                "画面窗口已隐藏，子会话和 Agent 都还在跑。",
                "原生画面",
                "点「开始预览」会重新接上，不会重建会话。");
            StatusText.Text = "预览已暂停。";
            return;
        }

        await StartPreviewAsync();
    }

    /// <summary>显示画面窗口：先摆位置再显示，避免在错位置闪一下。</summary>
    private void ShowSurface()
    {
        if (!_surface.IsRunning)
        {
            return;
        }

        _surfaceVisible = true;
        _surface.SetPip(_pip);
        _surface.SetBadge(_badgeOn, _badgeBottomLeft);
        _lastBounds = _pip ? PipBounds() : SurfaceBounds();
        _surface.SetBounds(_lastBounds.X, _lastBounds.Y, _lastBounds.Width, _lastBounds.Height);
        _surface.SetVisible(true);
        _follow.Start();
    }

    private void HideSurface()
    {
        _surfaceVisible = false;
        _follow.Stop();
        _surface.SetVisible(false);
    }

    /// <summary>
    /// 弹框期间先把画面藏起来。
    /// <para>
    /// 原生画面是**独立顶层窗口**，而 ContentDialog 画在控制台自己的窗口里——层级上弹框在下面，
    /// 长弹框的下半截正好被画面盖住，看着就是"框里没内容"。弹框本来就是模态的，
    /// 期间把画面藏掉最干净，关掉再放回来（位置、圆角、状态层都会重新对齐）。
    /// </para>
    /// </summary>
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        // 画面窗口可能是上一次运行留下的（本地标志位不知道它显示着），所以再问一次窗口本身。
        var restore = _surfaceVisible || (_surface.IsRunning && _surface.IsVisible);
        _dialogOpen = true;
        if (restore)
        {
            HideSurface();
        }

        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
            if (restore && !_exitConfirmed)
            {
                ShowSurface();
            }
        }
    }

    /// <summary>
    /// 打开原生画面：确保 Host 在跑 → 起画面进程（它自己连子会话）→ 等 Host 把 Agent 拉进这个会话。
    /// 画面是 RDP 直接解码绘制的，不再抓屏、不再传图。
    /// </summary>
    private async Task StartPreviewAsync()
    {
        _userPaused = false;

        try
        {
            if (!IpcClient.IsHostRunning())
            {
                ActionText.Text = "后台服务还没运行，先启动它（只弹一次 UAC）。";
                LaunchHost();
                await WaitForHostAsync();
                return;
            }

            if (!await EnsureSurfaceAsync())
            {
                ShowOverlay(
                    "画面进程起不来",
                    _surface.LastError ?? "未知原因",
                    "RDP 未连接",
                    "看 %LOCALAPPDATA%\\AgentDesk\\logs\\surface.log 里的最后几行。");
                return;
            }
        }
        catch (Exception exception)
        {
            WriteDebug("打开原生画面失败：" + exception);
            ShowOverlay("画面进程起不来", exception.GetBaseException().Message, "RDP 未连接", "详见 app.log。");
            return;
        }

        _previewing = true;
        PreviewImage.Source = null;
        OverlayHost.Visibility = Visibility.Collapsed;
        PipHint.Visibility = _pip ? Visibility.Visible : Visibility.Collapsed;
        ShowSurface();
        SyncPreviewButtons();
        ActionText.Text = "原生画面已连上，等 Agent 就绪…";

        for (var second = 1; second <= 60; second++)
        {
            await Task.Delay(1000);
            await RefreshStatusAsync();
            if (string.Equals(_status?.State, "Running", StringComparison.OrdinalIgnoreCase)
                && _agent?.Connected == true)
            {
                ActionText.Text = $"子会话就绪，原生画面已接管（会话 {_status?.ChildSessionId}）。";
                return;
            }
        }

        ActionText.Text = "画面已经出来了，但 Agent 还没连上：看底部状态和 host.log。";
    }

    /// <summary>画面进程只在自己没跑的时候启动；已经在跑就只按当前布局摆正。</summary>
    private async Task<bool> EnsureSurfaceAsync()
    {
        // 窗口刚出来那一两秒布局还没算完，这时候换算坐标会拿到 1×1、位置也在 0,0。
        for (var attempt = 0; attempt < 25 && SurfaceHost.ActualWidth < 8; attempt++)
        {
            await Task.Delay(200);
        }

        if (_surface.IsRunning)
        {
            var live = SurfaceBounds();
            _surface.SetBounds(live.X, live.Y, live.Width, live.Height);
            return true;
        }

        var display = DisplayArea.Primary;
        _desktopWidth = display.OuterBounds.Width;
        _desktopHeight = display.OuterBounds.Height;

        var bounds = SurfaceBounds();
        var host = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var ok = _surface.Start(host, bounds.X, bounds.Y, bounds.Width, bounds.Height, _desktopWidth, _desktopHeight);
        if (!ok)
        {
            WriteDebug("画面进程启动失败：" + (_surface.LastError ?? "未知") + $" rect={bounds.X},{bounds.Y} {bounds.Width}x{bounds.Height} parent=0x{host:X}");
        }
        else
        {
            WriteDebug($"画面进程已启动 pid={_surface.ProcessId} rect={bounds.X},{bounds.Y} {bounds.Width}x{bounds.Height} parent=0x{host:X}");
        }

        return ok;
    }

    /// <summary>画面区在屏幕上的像素位置（画面窗口是顶层窗口，要的是屏幕坐标）。</summary>
    private RectInt SurfaceBounds()
    {
        var element = (FrameworkElement)SurfaceHost;
        var scale = Content.XamlRoot?.RasterizationScale ?? 1.0;
        var local = new Point(0, 0);

        // WinUI 3 的 TransformToVisual 早期会抛 E_UNEXPECTED（布局还没算完），逐个退让。
        foreach (var target in new[] { RootGrid, Content as UIElement, null })
        {
            try
            {
                local = element.TransformToVisual(target).TransformPoint(new Point(0, 0));
                break;
            }
            catch (Exception)
            {
                // 换下一个目标。
            }
        }

        var origin = ClientArea.Origin(WinRT.Interop.WindowNative.GetWindowHandle(this));
        return new RectInt(
            (int)Math.Round(origin.X + (local.X * scale)),
            (int)Math.Round(origin.Y + (local.Y * scale)),
            Math.Max(1, (int)Math.Round(element.ActualWidth * scale)),
            Math.Max(1, (int)Math.Round(element.ActualHeight * scale)));
    }

    /// <summary>画中画的位置和大小：贴在本屏工作区右下角，固定 512×288 DIP，不可拖动不可改大小。</summary>
    private RectInt PipBounds()
    {
        var scale = Content.XamlRoot?.RasterizationScale ?? 1.0;
        if (scale <= 0)
        {
            scale = 1.0;
        }

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = area.WorkArea;
        var width = (int)Math.Round(PipWidth * scale);
        var height = (int)Math.Round(PipHeight * scale);
        var margin = (int)Math.Round(16 * scale);

        return new RectInt(
            work.X + work.Width - width - margin,
            work.Y + work.Height - height - margin,
            width,
            height);
    }

    private void OnSurfaceHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_surface.IsRunning || !_surfaceVisible || _pip)
        {
            return;
        }

        var bounds = SurfaceBounds();
        _surface.SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    /// <summary>
    /// 3 秒一次的后台探查：Host 起来了、会话 Running、Agent 已连入，就自动开始预览。
    /// 用户手动暂停过就不再自动抢回来，避免"我按了暂停它自己又跑"。
    /// </summary>
    private async void OnProbeTick(object? sender, object e)
    {
        // 模态弹框开着的时候别自动拉画面，否则原生画面是顶层窗口，会把弹框盖掉。
        if (_dialogOpen)
        {
            return;
        }

        // 画中画期间控制台是藏起来的：画面进程要是挂了，得把人叫回来，不能留一扇黑窗。
        if (_pip && !_surface.IsRunning)
        {
            WriteDebug("画中画期间画面进程不在了：收回控制台");
            ApplyPip();
            return;
        }

        if (_previewing || _userPaused)
        {
            return;
        }

        try
        {
            if (!IpcClient.IsHostRunning())
            {
                if (!_hostMissing)
                {
                    ShowHostMissing();
                }
                return;
            }

            await RefreshStatusAsync();
            var ready = string.Equals(_status?.State, "Running", StringComparison.OrdinalIgnoreCase)
                        && _agent?.Connected == true;
            if (ready)
            {
                await StartPreviewAsync();
            }
        }
        catch (Exception)
        {
            // 探查失败不打扰用户，下一轮再来。
        }
    }

    private void SyncPreviewButtons()
    {
        var text = _previewing ? "暂停预览" : "开始预览";
        PreviewButton.Content = text;
        CardPrimaryButton.Content = _hostMissing ? "启动后台服务（管理员）" : text;
    }

    private async void OnSingleFrameClick(object sender, RoutedEventArgs e)
    {
        await TakeSnapshotAsync();
    }

    private async void OnToggleWatchClick(object sender, RoutedEventArgs e)
    {
        var target = !_watchMode;
        await RunAsync(
            () => _client.Send<ResponseDto>(Commands.WatchMode, new { enabled = target }),
            target ? "已进入观看模式。" : "已退出观看模式。");
        await RefreshStatusAsync();
    }

    /// <summary>把画面区里的点换算成子会话屏幕坐标；点在黑边上就返回 false。</summary>
    private bool TryGetSessionPoint(Point point, out int x, out int y)
    {
        x = 0;
        y = 0;

        var area = SurfaceHost.ActualWidth > 0 ? SurfaceHost.ActualWidth : 1;
        var areaHeight = SurfaceHost.ActualHeight > 0 ? SurfaceHost.ActualHeight : 1;
        var scale = Math.Min(area / _desktopWidth, areaHeight / _desktopHeight);
        if (scale <= 0)
        {
            return false;
        }

        var offsetX = (area - _desktopWidth * scale) / 2;
        var offsetY = (areaHeight - _desktopHeight * scale) / 2;
        x = (int)Math.Round((point.X - offsetX) / scale);
        y = (int)Math.Round((point.Y - offsetY) / scale);

        return x >= 0 && y >= 0 && x < _desktopWidth && y < _desktopHeight;
    }

    /// <summary>指针移动：把子会话里的鼠标指针跟过来，这样悬停、hover 效果都对得上。</summary>
    private void OnPreviewPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_watchMode || !_previewing)
        {
            return;
        }

        var point = e.GetCurrentPoint(SurfaceHost).Position;
        if (!TryGetSessionPoint(point, out var x, out var y))
        {
            return;
        }

        // WinUI 的 PointerMoved 很密，40 ms 一次足够，别把 IPC 打满。
        var now = Environment.TickCount64;
        if (now - _lastMoveTick < 40)
        {
            return;
        }

        _lastMoveTick = now;
        _ = _client.Send<ResponseDto>(Commands.AgentMove, new { x, y });
    }

    private async void OnPreviewPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        if (_watchMode)
        {
            return;
        }

        var pointer = e.GetCurrentPoint(PreviewImage);
        var point = pointer.Position;
        if (!TryGetSessionPoint(point, out var x, out var y))
        {
            return;
        }

        var delta = pointer.Properties.MouseWheelDelta;
        var response = await Task.Run(
            () => _client.Send<ResponseDto>(Commands.AgentWheel, new { x, y, delta }));
        ActionText.Text = response.Ok
            ? $"已在子会话 ({x}, {y}) 滚轮 {delta}"
            : "滚轮失败：" + response.Message;
    }

    private void OnPreviewPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        EnsureKeyboardFocus();
    }

    /// <summary>
    /// 点完画面把键盘交给中转框。必须等这一轮指针处理结束再抢，
    /// 否则 WinUI 会在激活窗口时把焦点重新交给 InputSite，键盘就丢不到子会话。
    /// </summary>
    private void EnsureKeyboardFocus()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (KeySink.FocusState == FocusState.Unfocused)
            {
                KeySink.Focus(FocusState.Programmatic);
            }
        });
    }

    private async void OnPreviewPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_watchMode)
        {
            ActionText.Text = "观看模式下点击不会下发到子会话。";
            return;
        }

        EnsureKeyboardFocus();

        var point = e.GetCurrentPoint(PreviewImage).Position;
        if (!TryGetSessionPoint(point, out var x, out var y))
        {
            ActionText.Text = "点在画面黑边上了，没有下发。";
            return;
        }

        var button = e.GetCurrentPoint(PreviewImage).Properties.IsRightButtonPressed ? "right" : "left";
        var response = await Task.Run(
            () => _client.Send<ResponseDto>(Commands.AgentClick, new { x, y, button }));
        ActionText.Text = response.Ok
            ? $"已在子会话 ({x}, {y}) 点 {button}（窗口内点 {point.X:0},{point.Y:0}）"
            : "点击失败：" + response.Message;
    }

    /// <summary>
    /// 键盘：文本框负责把按键/输入法提交的字符落到 <c>KeySink.Text</c>，
    /// 这里取到就整段转发给子会话并清空，避免重复输入。
    /// </summary>
    private async void OnKeySinkTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSink || _watchMode)
        {
            return;
        }

        var text = KeySink.Text;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _suppressSink = true;
        KeySink.Text = string.Empty;
        _suppressSink = false;

        var response = await Task.Run(
            () => _client.Send<ResponseDto>(Commands.AgentType, new { text }));
        ActionText.Text = response.Ok
            ? $"已向子会话输入 {text.Length} 个字符：{text}"
            : "输入失败：" + response.Message;
    }

    /// <summary>功能键、方向键、Ctrl/Alt 组合这些不产生文本，走组合键通道。</summary>
    private async void OnKeySinkKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_watchMode)
        {
            return;
        }

        var combo = KeyName(e.Key);
        var hasCtrl = IsDown(VirtualKey.Control);
        var hasAlt = IsDown(VirtualKey.Menu);
        var hasShift = IsDown(VirtualKey.Shift);

        if (combo is null && !hasCtrl && !hasAlt)
        {
            // 普通字符交给 TextChanged 走 Unicode 输入，不拦截。
            return;
        }

        if (combo is null)
        {
            return;
        }

        var prefix = string.Empty;
        if (hasCtrl)
        {
            prefix += "ctrl+";
        }

        if (hasAlt)
        {
            prefix += "alt+";
        }

        if (hasShift)
        {
            prefix += "shift+";
        }

        e.Handled = true;
        var response = await Task.Run(
            () => _client.Send<ResponseDto>(Commands.AgentKey, new { keys = prefix + combo }));
        ActionText.Text = response.Ok
            ? $"已发送组合键 {prefix + combo}"
            : "组合键失败：" + response.Message;
    }

    private static bool IsDown(VirtualKey key)
    {
        return InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
    }

    private static string? KeyName(VirtualKey key)
    {
        return key switch
        {
            VirtualKey.Enter => "enter",
            VirtualKey.Tab => "tab",
            VirtualKey.Escape => "esc",
            VirtualKey.Back => "backspace",
            VirtualKey.Delete => "delete",
            VirtualKey.Insert => "insert",
            VirtualKey.Home => "home",
            VirtualKey.End => "end",
            VirtualKey.PageUp => "pageup",
            VirtualKey.PageDown => "pagedown",
            VirtualKey.Up => "up",
            VirtualKey.Down => "down",
            VirtualKey.Left => "left",
            VirtualKey.Right => "right",
            VirtualKey.F1 => "f1",
            VirtualKey.F2 => "f2",
            VirtualKey.F3 => "f3",
            VirtualKey.F4 => "f4",
            VirtualKey.F5 => "f5",
            VirtualKey.F6 => "f6",
            VirtualKey.F7 => "f7",
            VirtualKey.F8 => "f8",
            VirtualKey.F9 => "f9",
            VirtualKey.F10 => "f10",
            VirtualKey.F11 => "f11",
            VirtualKey.F12 => "f12",
            _ when (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down)
                     || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down))
                   && key >= VirtualKey.A && key <= VirtualKey.Z
                => ((char)('a' + (int)key - (int)VirtualKey.A)).ToString(),
            _ => null,
        };
    }

    private async void OnTopmostClick(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            ActionText.Text = "当前窗口不支持置顶。";
            return;
        }

        var target = !presenter.IsAlwaysOnTop;
        presenter.IsAlwaysOnTop = target;
        TopmostItem.IsChecked = target;
        ActionText.Text = target ? "窗口已置顶（WS_EX_TOPMOST 已生效）。" : "窗口已取消置顶。";
        await Task.CompletedTask;
    }

    /// <summary>
    /// 画中画：控制台整体收起来，画面浮成屏幕上一扇独立的置顶小窗。小窗上鼠标一动就冒出
    /// 右上角的「恢复原样」，按住画面能挪位置、贴边能改大小（480–1280 宽，恒定 16:9）。
    /// 小窗里照样一个事件都不往子会话送。
    /// </summary>
    private void OnCompactClick(object sender, RoutedEventArgs e)
    {
        _pip = !_pip;
        CompactItem.IsChecked = _pip;
        ApplyPip();
    }

    /// <summary>切换画中画：画面进程不重启，只是换位置、换置顶、开关输入转发，顺手把控制台藏起来或叫回来。</summary>
    private async void ApplyPip()
    {
        if (_pip && (!_surface.IsRunning || !_surfaceVisible))
        {
            // 画面进程不在了就没什么可浮的：先把控制台叫回来，免得人被困在半空。
            AppWindow.Show();
            Activate();
            _pip = false;
            CompactItem.IsChecked = false;
            ActionText.Text = "画面进程不在了，已收回控制台。";
            return;
        }

        if (!_surface.IsRunning || !_surfaceVisible)
        {
            _pip = false;
            CompactItem.IsChecked = false;
            ActionText.Text = "还没有画面：先在控制台里把预览跑起来。";
            return;
        }

        if (_pip)
        {
            var bounds = PipBounds();
            _lastBounds = bounds;
            _surface.SetPip(true);
            _surface.SetBadge(_badgeOn, _badgeBottomLeft);
            _surface.SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            _surface.SetVisible(true);
            _follow.Stop();
            PipHint.Visibility = Visibility.Visible;
            OverlayHost.Visibility = Visibility.Collapsed;
            ActionText.Text = "画中画：鼠标移上去右上角就有「恢复原样」，拖画面换地方，拖边改大小。";

            // 让画面先置顶、贴位，再把控制台收起来——否则会闪一下空窗口。
            await Task.Delay(180);
            AppWindow.Hide();
            return;
        }

        AppWindow.Show();
        Activate();

        // 控制台先露面，画面窗口才能稳稳压在它上面（owner 关系），布局也要等一帧才准。
        await Task.Delay(180);

        OverlayHost.Visibility = _previewing ? Visibility.Collapsed : Visibility.Visible;
        PipHint.Visibility = Visibility.Collapsed;
        _surface.SetPip(false);
        var back = SurfaceBounds();
        _lastBounds = back;
        _surface.SetBounds(back.X, back.Y, back.Width, back.Height);
        _surface.SetVisible(true);
        _follow.Start();
        ActionText.Text = "已关闭画中画，画面回到控制台，可以继续操作。";
    }

    // ---- 画中画状态层（agent 动态角标）的设置 ----

    private static readonly string UiSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk", "ui.json");

    private bool _badgeOn = true;
    private bool _badgeBottomLeft;

    private void OnBadgeClick(object sender, RoutedEventArgs e)
    {
        _badgeOn = BadgeItem.IsChecked;
        SyncBadgeUi();
        ActionText.Text = _badgeOn
            ? "状态层已开：画中画左上角会显示 agent 当前在干什么。"
            : "状态层已关：画中画只剩画面。";
    }

    private void OnBadgeCornerClick(object sender, RoutedEventArgs e)
    {
        _badgeBottomLeft = !_badgeBottomLeft;
        SyncBadgeUi();
        ActionText.Text = $"状态层位置：{(_badgeBottomLeft ? "左下" : "左上")}。";
    }

    private void SyncBadgeUi()
    {
        BadgeItem.IsChecked = _badgeOn;
        BadgeCornerItem.Text = _badgeBottomLeft ? "状态层位置：左下" : "状态层位置：左上";
        _surface.SetBadge(_badgeOn, _badgeBottomLeft);
        SaveUiSettings();
    }

    private void LoadUiSettings()
    {
        try
        {
            if (File.Exists(UiSettingsPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(UiSettingsPath));
                var root = document.RootElement;
                if (root.TryGetProperty("badgeOn", out var on))
                {
                    _badgeOn = on.GetBoolean();
                }

                if (root.TryGetProperty("badgeBottomLeft", out var corner))
                {
                    _badgeBottomLeft = corner.GetBoolean();
                }
            }
        }
        catch (Exception)
        {
            // 设置文件坏了就用默认值，不影响启动。
        }

        BadgeItem.IsChecked = _badgeOn;
        BadgeCornerItem.Text = _badgeBottomLeft ? "状态层位置：左下" : "状态层位置：左上";
    }

    private void SaveUiSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UiSettingsPath)!);
            File.WriteAllText(
                UiSettingsPath,
                JsonSerializer.Serialize(new { badgeOn = _badgeOn, badgeBottomLeft = _badgeBottomLeft }));
        }
        catch (Exception)
        {
            // 存不下来也只是下次启动回到默认值。
        }
    }

    private void OnFillClick(object sender, RoutedEventArgs e)
    {
        var fill = PreviewImage.Stretch != Stretch.UniformToFill;
        PreviewImage.Stretch = fill ? Stretch.UniformToFill : Stretch.Uniform;
        FillItem.IsChecked = fill;
        ActionText.Text = fill ? "画面改为填充：裁掉多余边缘。" : "画面改为适应：完整显示。";
    }

    private async void OnSendDesktopClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(
            () => _client.Send<ResponseDto>(Commands.AgentKey, new { keys = "Win+D" }),
            "已向子会话发送 Win+D。");
    }

    private async void OnSendTaskViewClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(
            () => _client.Send<ResponseDto>(Commands.AgentKey, new { keys = "Win+Tab" }),
            "已向子会话发送 Win+Tab。");
    }

    private void OnOpenShotsClick(object sender, RoutedEventArgs e)
    {
        var directory = ShotDirectory();
        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
    }

    private async void OnLogoffClick(object sender, RoutedEventArgs e)
    {
        _previewing = false;
        HideSurface();
        SyncPreviewButtons();
        await RunAsync(() => _client.Send<ResponseDto>(Commands.Logoff), "会话已注销。");
        await RefreshStatusAsync();
    }

    /// <summary>
    /// 抓一张存到截图目录。<paramref name="maxWidth"/> 用界面当前尺寸，够看清文字又不至于生成几 MB 的图。
    /// </summary>
    private async Task TakeSnapshotAsync()
    {
        if (!IpcClient.IsHostRunning())
        {
            ActionText.Text = "后台服务没运行，抓不了。";
            return;
        }

        var directory = ShotDirectory();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"snapshot-{DateTime.Now:HHmmss}.jpg");
        var watch = Stopwatch.StartNew();

        var response = await Task.Run(
            () => _client.Send<ResponseDto>(Commands.AgentCapture, new { path, maxWidth = _desktopWidth }));

        if (!response.Ok || string.IsNullOrEmpty(response.Message))
        {
            ActionText.Text = "抓一张失败：" + (response.Message ?? "Agent 未连入");
            return;
        }

        var size = new FileInfo(response.Message).Length / 1024;
        ActionText.Text = $"已抓一张：{Path.GetFileName(response.Message)}（{size} KB，{watch.ElapsedMilliseconds} ms）";
    }

    /// <summary>Host 不在时的统一表现：卡片换成"需要管理员"，主按钮改成拉起后台服务。</summary>
    private void ShowHostMissing()
    {
        _hostMissing = true;
        _previewing = false;
        ClearFrame();
        SyncPreviewButtons();
        ShowOverlay(
            "后台服务未运行",
            "点下面的按钮拉起 AgentDesk.Host，它会弹一次 UAC，点「是」即可；控制台本身不提权。",
            "需要管理员权限",
            "Host 负责创建子会话、把 Agent 拉进会话，这些操作普通权限做不到。会话建好后这里会自动换成画面。");
        StatusText.Text = "后台服务未运行。";
        StatusDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    private void ShowOverlay(string title, string subtitle, string infoTitle, string infoLine)
    {
        // 状态卡出现就意味着没有活画面：把原生画面窗口也藏掉，黑底不透明，绝不残留上一帧。
        ClearFrame();
        PipHint.Visibility = Visibility.Collapsed;
        CardTitle.Text = title;
        CardSubtitle.Text = subtitle;
        CardInfoTitle.Text = infoTitle;
        CardInfoLine.Text = infoLine;
        OverlayHost.Visibility = Visibility.Visible;
    }

    /// <summary>撤掉所有画面来源（旧截图和原生窗口），画面区回到纯黑。</summary>
    private void ClearFrame()
    {
        PreviewImage.Source = null;
        HideSurface();
    }

    private static string ShotDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "shots");

    /// <summary>启动流程：Host 在跑就直接接上画面，省掉一次点击。</summary>
    private async Task LoadAsync()
    {
        await RefreshStatusAsync();
        if (IpcClient.IsHostRunning())
        {
            await StartPreviewAsync();
        }
    }

    private async Task RefreshStatusAsync()
    {
        if (!IpcClient.IsHostRunning())
        {
            ShowHostMissing();
            return;
        }

        _hostMissing = false;
        CardPrimaryButton.Content = _previewing ? "暂停预览" : "开始预览";

        try
        {
            _status = await Task.Run(() => _client.Send<StatusDto>(Commands.Status));
            _agent = await Task.Run(() => _client.Send<AgentStatusDto>(Commands.AgentStatus));

            _watchMode = _status.WatchMode;
            WatchButton.Content = _watchMode ? "控制模式" : "观看模式";
            WatchBadge.Visibility = _watchMode ? Visibility.Visible : Visibility.Collapsed;

            var running = string.Equals(_status.State, "Running", StringComparison.OrdinalIgnoreCase);
            var details =
                $"会话 {_status.State} · id {_status.ChildSessionId} · 输入屏蔽 {(_status.InputBlocked ? "开" : "关")} · " +
                $"观看模式 {(_watchMode ? "开" : "关")} · " +
                $"Agent {(_agent.Connected ? $"已连入 pid {_agent.Pid} / 会话 {_agent.Session}" : "未连入")}";
            StatusDot.Fill = new SolidColorBrush(_agent.Connected && running
                ? Windows.UI.Color.FromArgb(255, 76, 175, 80)
                : Windows.UI.Color.FromArgb(255, 205, 70, 66));

            if (running)
            {
                // 会话在跑：画面由原生窗口直接显示，状态卡收起来。
                CardInfoLine.Text = details;
                if (_previewing)
                {
                    OverlayHost.Visibility = Visibility.Collapsed;
                    if (!_surfaceVisible)
                    {
                        ShowSurface();
                    }
                }

                if (!_agent.Connected)
                {
                    ActionText.Text = "会话在跑，但 Agent 未连入：画面仍然是原生的，只是暂时不能操作。";
                }
            }
            else
            {
                ShowOverlay(
                    "子会话未就绪",
                    "点“开始预览”会重新接上画面；若持续失败，看底部状态里的最近错误。",
                    "RDP 未连接",
                    details + (_status.LastError is null ? string.Empty : $" · 最近错误：{_status.LastError}"));
            }

            StatusText.Text = details + (_status.LastError is null ? string.Empty : $" · 错误：{_status.LastError}");
        }
        catch (Exception ex)
        {
            StatusText.Text = "查询状态失败：" + ex.Message;
        }
    }

    private async Task RunAsync(Func<ResponseDto> action, string successPrefix)
    {
        if (!IpcClient.IsHostRunning())
        {
            StatusText.Text = "Host 未运行。请先以管理员身份启动 AgentDesk.Host.exe。";
            return;
        }

        try
        {
            var response = await Task.Run(action);
            ActionText.Text = response.Ok
                ? successPrefix + (response.Message ?? string.Empty)
                : "失败：" + response.Message;
        }
        catch (Exception ex)
        {
            StatusText.Text = "命令失败：" + ex.Message;
        }
    }

    private delegate IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Win32Point Reserved;
        public Win32Point MaxSize;
        public Win32Point MaxPosition;
        public Win32Point MinTrackSize;
        public Win32Point MaxTrackSize;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProcW(IntPtr previous, IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}




