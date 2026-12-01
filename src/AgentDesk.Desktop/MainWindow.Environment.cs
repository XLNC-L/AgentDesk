using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentDesk.Core.Contract;
using Brush = System.Windows.Media.Brush;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using UiButton = Wpf.Ui.Controls.Button;
using UiProgressRing = Wpf.Ui.Controls.ProgressRing;

namespace AgentDesk.Desktop;

/// <summary>
/// 环境自检：右侧抽屉里摆 8 行，逐条真跑 <c>environmentCheck</c>，
/// 转圈 → 勾/感叹号/红叉，能修的显示「修复」，修完就地再查一次。
/// </summary>
public partial class MainWindow
{
    private readonly Dictionary<string, EnvRow> _envRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EnvironmentItemDto?> _envResults = new(StringComparer.Ordinal);
    private readonly HashSet<string> _envFailed = new(StringComparer.Ordinal);
    private List<EnvironmentPlanItemDto> _envPlan = new();
    private int _envChecked;
    private bool _envRunning;

    private sealed class EnvRow
    {
        public StackPanel Root { get; init; } = null!;

        public SymbolIcon Icon { get; init; } = null!;

        public UiProgressRing Ring { get; init; } = null!;

        public TextBlock Title { get; init; } = null!;

        public TextBlock Summary { get; init; } = null!;

        public TextBlock Detail { get; init; } = null!;

        public TextBlock Error { get; init; } = null!;

        public UiButton Fix { get; init; } = null!;

        /// <summary>当前挂的修复处理器，换结果时要摘掉，不然会越挂越多。</summary>
        public RoutedEventHandler? FixHandler { get; set; }
    }

    private void OnEnvCheckClick(object sender, RoutedEventArgs e) => _ = OpenEnvironmentPaneAsync();

    private async Task OpenEnvironmentPaneAsync()
    {
        SettingsPane.Visibility = Visibility.Collapsed;
        EnvPane.Visibility = Visibility.Visible;

        if (_envRunning)
        {
            return;
        }

        if (!IpcClient.IsHostRunning())
        {
            EnvHeadline.Text = "后台服务没在跑，自检要由提权端读服务/注册表，先点「启动后台服务」。";
            EnvList.Children.Clear();
            App.Log("环境自检：Host 未运行");
            return;
        }

        await RunEnvironmentCheckAsync();
    }

    private async Task RunEnvironmentCheckAsync()
    {
        if (_envRunning)
        {
            return;
        }

        _envRunning = true;
        EnvRerunButton.IsEnabled = false;
        EnvBusy.Visibility = Visibility.Visible;
        EnvList.Children.Clear();
        _envRows.Clear();
        _envResults.Clear();
        _envFailed.Clear();
        _envChecked = 0;

        var started = DateTime.UtcNow;
        try
        {
            var plan = await Task.Run(() => new IpcClient().Send<List<EnvironmentPlanItemDto>>(Commands.EnvironmentPlan));
            if (plan is null || plan.Count == 0)
            {
                EnvHeadline.Text = "后台服务没给出检查清单。";
                return;
            }

            _envPlan = plan;
            foreach (var entry in plan)
            {
                _envResults[entry.Id] = null;
                var row = CreateEnvRow();
                SetEnvRowWaiting(row, entry.Title);
                _envRows[entry.Id] = row;
                EnvList.Children.Add(row.Root);
            }

            // 先把行和转圈画出来，再开始跑；否则第一项还没看见就查完了。
            await Task.Delay(160);

            UpdateEnvHeadline();

            foreach (var entry in plan)
            {
                await CheckEnvOneAsync(entry);
            }

            App.Log($"环境自检完成：{plan.Count} 项，用时 {(DateTime.UtcNow - started).TotalMilliseconds:F0}ms");
        }
        catch (Exception exception)
        {
            EnvHeadline.Text = "环境自检失败：" + exception.Message;
            App.Log("环境自检失败：" + exception);
        }
        finally
        {
            _envRunning = false;
            EnvBusy.Visibility = Visibility.Collapsed;
            EnvRerunButton.IsEnabled = true;
        }
    }

    private async Task CheckEnvOneAsync(EnvironmentPlanItemDto entry)
    {
        var row = _envRows[entry.Id];
        SetEnvRowPending(row, entry.Title, "检查中…");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        EnvironmentItemDto? item = null;
        string? error = null;
        try
        {
            item = await Task.Run(() => new IpcClient().Send<EnvironmentItemDto>(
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

        // 单项检查通常几毫秒，转圈会一闪到看不见；这里只托住一个"看得见"的下限，
        // 进度对应的是这一项真的在跑，不是拿定时器凑出来的假进度。
        var rest = 140 - watch.ElapsedMilliseconds;
        if (rest > 0)
        {
            await Task.Delay((int)rest);
        }

        if (item is null)
        {
            _envFailed.Add(entry.Id);
            SetEnvRowFailed(row, entry.Title, error ?? "检查失败。");
        }
        else
        {
            _envFailed.Remove(entry.Id);
            SetEnvRowResult(row, item, () => _ = FixEnvAsync(entry, row));
        }

        _envResults[entry.Id] = item;
        _envChecked++;
        UpdateEnvHeadline();
    }

    private async Task FixEnvAsync(EnvironmentPlanItemDto entry, EnvRow row)
    {
        row.Fix.IsEnabled = false;
        SetEnvRowPending(row, entry.Title, "正在修复…");

        try
        {
            var response = await Task.Run(() => new IpcClient().Send<ResponseDto>(
                Commands.EnvironmentFix, new { id = entry.Id }));

            if (response is null || !response.Ok)
            {
                var reason = response?.Message ?? "后台服务无响应";
                _envFailed.Add(entry.Id);
                _envResults[entry.Id] = null;
                SetEnvRowFailed(row, entry.Title, "修复失败：" + reason);
                ActionText.Text = "修复失败：" + reason;
                UpdateEnvHeadline();
                return;
            }

            ActionText.Text = response.Message ?? "已修复";
            App.Log($"环境修复 {entry.Id}：{response.Message}");
        }
        catch (Exception exception)
        {
            _envFailed.Add(entry.Id);
            _envResults[entry.Id] = null;
            SetEnvRowFailed(row, entry.Title, "修复失败：" + exception.Message);
            UpdateEnvHeadline();
            return;
        }

        // 修完必须再查一遍：勾是复查出来的，不是修完就直接给。
        _envChecked--;
        await CheckEnvOneAsync(entry);
    }

    private void OnEnvRerunClick(object sender, RoutedEventArgs e) => _ = RunEnvironmentCheckAsync();

    private void OnEnvCloseClick(object sender, RoutedEventArgs e)
    {
        EnvPane.Visibility = Visibility.Collapsed;
        RelayoutSurfaceDeferred();
    }

    private void UpdateEnvHeadline()
    {
        var problems = _envResults.Values.Count(item => item is { Level: "warning" or "blocked" });
        var notices = _envResults.Values.Count(item => item is { Level: "notice" });
        var finished = _envResults.Values.Count(item => item is not null);
        var total = _envResults.Count;

        if (_envFailed.Count > 0)
        {
            EnvHeadline.Text = problems > 0
                ? $"{_envFailed.Count} 项没查成，另有 {problems} 项需要注意。"
                : $"{_envFailed.Count} 项没查成，点「重新自检」再试。";
            return;
        }

        if (finished < total)
        {
            EnvHeadline.Text = problems > 0
                ? $"正在检查… {_envChecked}/{total}，已发现 {problems} 项需要注意。"
                : $"正在检查… {_envChecked}/{total}";
            return;
        }

        EnvHeadline.Text = problems > 0
            ? $"{problems} 项需要注意，其余正常。"
            : notices > 0
                ? $"{total} 项检查未见异常，其中 {notices} 项仅供参考。"
                : $"{total} 项检查全部正常。";
    }

    private static EnvRow CreateEnvRow()
    {
        var icon = new SymbolIcon
        {
            Symbol = SymbolRegular.Checkmark24,
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };

        var ring = new UiProgressRing
        {
            IsIndeterminate = false,
            Width = 18,
            Height = 18,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        // 图标和转圈占同一格，切换的是可见性，行高不会跳。
        var slot = new Grid { Width = 20, Height = 20 };
        slot.Children.Add(icon);
        slot.Children.Add(ring);

        var title = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "AdTextPrimary");

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(slot);
        Grid.SetColumn(title, 1);
        title.Margin = new Thickness(8, 0, 0, 0);
        head.Children.Add(title);

        var indent = new Thickness(28, 0, 0, 0);

        var summary = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = indent,
        };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "AdTextSecondary");
        summary.FontSize = 12.5;

        var detail = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = indent,
            Visibility = Visibility.Collapsed,
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "AdTextTertiary");
        detail.FontSize = 12.5;

        var error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = indent,
            Visibility = Visibility.Collapsed,
        };
        error.SetResourceReference(TextBlock.ForegroundProperty, "AdBadRed");
        error.FontSize = 12.5;

        var fix = new UiButton
        {
            Content = "修复",
            Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12,
            Margin = new Thickness(28, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed,
        };

        var root = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        root.Children.Add(head);
        root.Children.Add(summary);
        root.Children.Add(detail);
        root.Children.Add(error);
        root.Children.Add(fix);

        return new EnvRow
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

    /// <summary>还没轮到这一项：标题先摆上去，摘要写「等待检查…」，不转圈。</summary>
    private static void SetEnvRowWaiting(EnvRow row, string title)
    {
        row.Ring.IsIndeterminate = false;
        row.Ring.Visibility = Visibility.Collapsed;
        row.Icon.Visibility = Visibility.Collapsed;
        row.Title.Text = title;
        row.Summary.Text = "等待检查…";
        row.Detail.Visibility = Visibility.Collapsed;
        row.Error.Visibility = Visibility.Collapsed;
        row.Fix.Visibility = Visibility.Collapsed;
    }

    private static void SetEnvRowPending(EnvRow row, string title, string note)
    {
        row.Ring.IsIndeterminate = true;
        row.Ring.Visibility = Visibility.Visible;
        row.Icon.Visibility = Visibility.Collapsed;
        row.Title.Text = title;
        row.Summary.Text = note;
        row.Detail.Visibility = Visibility.Collapsed;
        row.Error.Visibility = Visibility.Collapsed;
        row.Fix.Visibility = Visibility.Collapsed;
    }

    private static void SetEnvRowResult(EnvRow row, EnvironmentItemDto item, Action onFix)
    {
        row.Ring.IsIndeterminate = false;
        row.Ring.Visibility = Visibility.Collapsed;
        row.Icon.Symbol = SymbolFor(item.Level);
        row.Icon.SetResourceReference(SymbolIcon.ForegroundProperty, BrushKeyFor(item.Level));
        row.Icon.Visibility = Visibility.Visible;

        row.Title.Text = item.Title;
        row.Summary.Text = item.Summary;
        row.Detail.Text = item.Detail;
        row.Detail.Visibility = string.IsNullOrWhiteSpace(item.Detail) ? Visibility.Collapsed : Visibility.Visible;
        row.Error.Visibility = Visibility.Collapsed;

        row.Fix.Visibility = item.Fixable ? Visibility.Visible : Visibility.Collapsed;
        row.Fix.IsEnabled = true;
        if (row.FixHandler is not null)
        {
            row.Fix.Click -= row.FixHandler;
        }

        row.FixHandler = (_, _) => onFix();
        row.Fix.Click += row.FixHandler;
    }

    private static void SetEnvRowFailed(EnvRow row, string title, string message)
    {
        row.Ring.IsIndeterminate = false;
        row.Ring.Visibility = Visibility.Collapsed;
        row.Icon.Symbol = SymbolRegular.ErrorCircle24;
        row.Icon.SetResourceReference(SymbolIcon.ForegroundProperty, "AdBadRed");
        row.Icon.Visibility = Visibility.Visible;

        row.Title.Text = title;
        row.Summary.Text = "这一项没查成";
        row.Detail.Visibility = Visibility.Collapsed;
        row.Error.Text = message;
        row.Error.Visibility = Visibility.Visible;
        row.Fix.Visibility = Visibility.Collapsed;
    }

    private static SymbolRegular SymbolFor(string level) => level switch
    {
        "blocked" => SymbolRegular.ErrorCircle24,
        "warning" => SymbolRegular.Warning24,
        "notice" => SymbolRegular.Info24,
        _ => SymbolRegular.CheckmarkCircle24,
    };

    private static string BrushKeyFor(string level) => level switch
    {
        "blocked" => "AdBadRed",
        "warning" => "AdWarnAmber",
        "notice" => "AdAccent",
        _ => "AdOkGreen",
    };
}
