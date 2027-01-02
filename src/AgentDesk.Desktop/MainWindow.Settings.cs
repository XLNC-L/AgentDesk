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
    // 设置抽屉开着的时候，画面相关项有没有被动过。只有动过才重排/重设会话分辨率：
    // 以前关抽屉每次都无条件"关缩放 → 重设分辨率 → 再开缩放 → 整窗重绘"，
    // 明明只是改了图标显示，画面也要白闪两下。
    private bool _displayModeDirty;   // 画面自适应缩放 / 会话分辨率
    private bool _displayLayoutDirty; // 固定比例 / 铺满可用区域

    /// <summary>
    /// 设置做成右侧抽屉：RDP 画面是真正的 HWND，WPF 浮层盖不住它，
    /// 以前把画面藏掉再弹对话框，看起来就像"打开设置画面就黑了"。
    /// </summary>
    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (SettingsPane.IsVisible) return;
        App.Settings.AlwaysAdmin = AdminLaunch.IsInstalled();
        App.Settings.BackgroundOnLogon = BackgroundLaunch.IsInstalled();
        _settingsBackup = App.Settings.Clone();
        _displayModeDirty = false;
        _displayLayoutDirty = false;

        ThemeSystemRadio.IsChecked = App.Settings.Theme == "system";
        ThemeDarkRadio.IsChecked = App.Settings.Theme == "dark";
        ThemeLightRadio.IsChecked = App.Settings.Theme == "light";
        IconCheck.IsChecked = App.Settings.ShowIcons;
        IconOnlyCheck.IsChecked = App.Settings.IconOnly;
        IconOnlyCheck.IsEnabled = App.Settings.ShowIcons;
        AutoTakeoverCheck.IsChecked = App.Settings.AutoTakeover;
        AutoReleaseBox.Text = App.Settings.AutoReleaseSecondsEffective.ToString();
        AutoReleaseBox.IsEnabled = App.Settings.AutoTakeover;
        AdaptiveCheck.IsChecked = App.Settings.AdaptiveScale;
        AspectCheck.IsChecked = App.Settings.LockAspect;
        FillCheck.IsChecked = App.Settings.FillScreen;
        FillCheck.IsEnabled = App.Settings.LockAspect;
        ShotFolderCheck.IsChecked = App.Settings.OpenShotFolder;
        SelectResolutionItem(App.Settings.DesktopSize);
        CloseAskRadio.IsChecked = App.Settings.CloseAction == "ask";
        CloseTrayRadio.IsChecked = App.Settings.CloseAction == "tray";
        CloseExitRadio.IsChecked = App.Settings.CloseAction == "exit";
        ReleaseCheck.IsChecked = App.Settings.ReleaseSurfaceOnTray;
        AutoPipCheck.IsChecked = App.Settings.AutoPictureInPicture;
        AlwaysAdminCheck.IsChecked = App.Settings.AlwaysAdmin;
        // 以"系统里真有这个任务"为准：任务被人删了、被组策略清了，这里就不该还显示勾着。
        BackgroundCheck.IsChecked = App.Settings.BackgroundOnLogon;
        SessionPasswordBox.Password = App.Settings.SessionPassword;
        SyncSurfaceOptionStates();
        RefreshRuleTargets();

        SettingsPane.Visibility = Visibility.Visible;
        EnvPane.Visibility = Visibility.Collapsed;
        ActionText.Text = "设置：改完点保存生效";
    }

    /// <summary>一键复制：把接入说明塞进剪贴板，按钮上闪一下确认（状态行一直在刷，靠它留不住）。</summary>
    private async void OnCopyPromptClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var http = AgentDesk.Core.Contract.HttpEndpointStore.Load();
            System.Windows.Clipboard.SetText(AgentDesk.Core.Contract.PromptText.Build(http));
            ActionText.Text = "提示词已复制"
                              + (http is null ? "（后台服务没跑，只写了命令行和 MCP 两种方式）" : "（含 HTTP 地址和令牌）");
            await FlashCopyAsync(PromptCopyButton, "已复制 ✓");
        }
        catch (Exception ex)
        {
            ActionText.Text = "复制失败：" + ex.Message;
        }
    }

    private async void OnCopyMcpClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var mcp = AgentDesk.Core.Contract.PromptText.McpPath;
            if (!System.IO.File.Exists(mcp))
            {
                ActionText.Text = "没找到 agentdesk-mcp.exe：先构建 AgentDesk.Mcp，或把 MCP 放到控制台同目录";
                return;
            }

            var path = mcp.Replace("\\", "\\\\");
            var json = "{\n  \"mcpServers\": {\n    \"agentdesk\": {\n      \"command\": \"" + path + "\"\n    }\n  }\n}";
            System.Windows.Clipboard.SetText(json);
            ActionText.Text = "MCP 配置已复制：贴进 MCP 客户端的配置文件";
            await FlashCopyAsync(McpCopyButton, "已复制 ✓");
        }
        catch (Exception ex)
        {
            ActionText.Text = "复制失败：" + ex.Message;
        }
    }

    // ── Agent 规则文件：写入 / 一键还原 ─────────────────────────────

    /// <summary>列表里每行的状态文字，写完 / 还原完要回来改它。</summary>
    private readonly Dictionary<string, TextBlock> _ruleStatus = new();

    /// <summary>重建规则文件列表：一行一个文件，带状态和移除按钮。</summary>
    private void RefreshRuleTargets()
    {
        RuleTargetList.Children.Clear();
        _ruleStatus.Clear();

        var targets = App.Settings.RuleTargets;
        RuleEmptyHint.Visibility = targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var path in targets.ToList())
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock
            {
                Text = Path.GetFileName(path),
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = path,
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "AdTextPrimary");

            var state = new TextBlock
            {
                Text = File.Exists(path) ? "还没写入" : "文件不见了",
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = path,
            };
            state.SetResourceReference(TextBlock.ForegroundProperty, "AdTextSecondary");

            info.Children.Add(name);
            info.Children.Add(state);
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            var remove = new UiButton
            {
                Content = "移除",
                Padding = new Thickness(10, 2, 10, 2),
                VerticalAlignment = VerticalAlignment.Center,
            };
            remove.Click += (_, _) =>
            {
                App.Settings.RuleTargets.Remove(path);
                SaveRuleTargets();
                RefreshRuleTargets();
                ActionText.Text = "已从列表移除；文件里写进去的内容还在，要撤点「一键还原」";
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);

            RuleTargetList.Children.Add(row);
            _ruleStatus[path] = state;
        }
    }

    /// <summary>选规则文件。只收本机已有文件，不做自动扫描——各家把规则放哪儿没个准。</summary>
    private void OnRuleAddClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要接入的 agent 规则文件",
            Filter = "规则文件|*.md;*.mdc;*.txt;*.cursorrules;*.instructions|所有文件|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var added = 0;
        foreach (var path in dialog.FileNames)
        {
            if (App.Settings.RuleTargets.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            App.Settings.RuleTargets.Add(path);
            added++;
        }

        SaveRuleTargets();
        RefreshRuleTargets();
        ActionText.Text = added > 0
            ? $"已添加 {added} 个文件，点「写入全部」生效"
            : "这些文件已经在列表里了";
    }

    /// <summary>逐个写入。一个文件失败不影响其余文件。</summary>
    private async void OnRuleApplyAllClick(object sender, RoutedEventArgs e)
    {
        var targets = App.Settings.RuleTargets.ToList();
        if (targets.Count == 0)
        {
            ActionText.Text = "先选一个规则文件";
            return;
        }

        var ok = 0;
        var problems = new List<string>();
        foreach (var path in targets)
        {
            var good = RuleWriter.TryApply(path, out var message);
            if (good)
            {
                ok++;
            }
            else
            {
                problems.Add(Path.GetFileName(path) + "：" + message);
            }

            if (_ruleStatus.TryGetValue(path, out var state))
            {
                state.Text = (good ? "已写入 · " : "失败 · ") + message;
            }

            await Task.Yield();
        }

        ActionText.Text = problems.Count == 0
            ? $"写入完成：{ok} 个文件"
            : $"写入 {ok} 个，{problems.Count} 个没成功——" + problems[0];
    }

    /// <summary>一键还原：把每个文件里的受管段落整段删掉，成功的从列表摘掉。</summary>
    private async void OnRuleRevertAllClick(object sender, RoutedEventArgs e)
    {
        var targets = App.Settings.RuleTargets.ToList();
        if (targets.Count == 0)
        {
            ActionText.Text = "列表是空的，没有要还原的文件";
            return;
        }

        var confirmed = await ShowModalAsync("把所有文件里的 AgentDesk 段落撤掉？",
            "只删两端标记之间的那一段，文件里其他内容一个字不动。还原之后列表也会清空。",
            "还原", "取消", SymbolRegular.ArrowUndo24);
        if (!confirmed)
        {
            return;
        }

        var ok = 0;
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var firstProblem = string.Empty;

        foreach (var path in targets)
        {
            var good = RuleWriter.TryRevert(path, out var message);
            if (good)
            {
                ok++;
            }
            else
            {
                failed.Add(path);
                firstProblem = firstProblem.Length == 0 ? Path.GetFileName(path) + "：" + message : firstProblem;
            }

            if (_ruleStatus.TryGetValue(path, out var state))
            {
                state.Text = (good ? "已还原 · " : "还原失败 · ") + message;
            }

            await Task.Yield();
        }

        // 还原成功的从列表摘掉；失败的留着，好让人知道哪个还得手工收拾。
        App.Settings.RuleTargets.RemoveAll(path => !failed.Contains(path));
        SaveRuleTargets();
        RefreshRuleTargets();

        ActionText.Text = failed.Count == 0
            ? $"已还原 {ok} 个文件"
            : $"还原 {ok} 个，{failed.Count} 个没成功——" + firstProblem;
    }

    private static async Task FlashCopyAsync(System.Windows.Controls.ContentControl button, string text)
    {
        var original = button.Content;
        button.Content = text;
        await Task.Delay(1500);
        button.Content = original;
    }

    private void OnThemeRadioChecked(object sender, RoutedEventArgs e)    {        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.Theme = (sender as RadioButton)?.Tag as string ?? "system";
        App.ApplyTheme();
    }

    /// <summary>关窗口时的行为：只在设置抽屉打开时改，关抽屉靠「保存 / 取消」决定留不留。</summary>
    private void OnCloseActionChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.CloseAction = (sender as RadioButton)?.Tag as string ?? "ask";
    }

    private void OnIconCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.ShowIcons = IconCheck.IsChecked == true;

        // 图标都没了，「只显示图标」就是一句空话：跟着关掉并灰掉。
        IconOnlyCheck.IsEnabled = App.Settings.ShowIcons;
        if (!App.Settings.ShowIcons && App.Settings.IconOnly)
        {
            App.Settings.IconOnly = false;
            IconOnlyCheck.IsChecked = false;
        }

        ApplyButtonIcons();
    }

    private void OnIconOnlyChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.IconOnly = IconOnlyCheck.IsChecked == true;

        // 反过来也可以：勾了只显示图标，说明用户要图标，自动把「显示图标」补上。
        if (App.Settings.IconOnly && !App.Settings.ShowIcons)
        {
            App.Settings.ShowIcons = true;
            IconCheck.IsChecked = true;
        }

        ApplyButtonIcons();
    }

    /// <summary>
    /// 自动接管开关：勾上就立刻生效，不用等「保存」——人勾这一下就是想马上试。
    /// 关掉之后钩子还挂着（它只是发通知），只是通知进来时不再发接管。
    /// </summary>
    private void OnAutoTakeoverChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.AutoTakeover = AutoTakeoverCheck.IsChecked == true;
        _autoTakeover = App.Settings.AutoTakeover;
        AutoReleaseBox.IsEnabled = App.Settings.AutoTakeover;
        App.Log($"自动接管 → {(_autoTakeover ? "开" : "关")}");
    }

    private void OnAutoReleaseCommitting(object sender, RoutedEventArgs e) => CommitAutoReleaseSeconds();

    private void OnAutoReleaseKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter)
        {
            return;
        }

        CommitAutoReleaseSeconds();
        e.Handled = true;
    }

    /// <summary>停手几秒交回：只收 5~600 的整数，填坏了就退回上次的值，别让人对着一个空框猜。</summary>
    private void CommitAutoReleaseSeconds()
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        if (!int.TryParse(AutoReleaseBox.Text.Trim(), out var seconds))
        {
            AutoReleaseBox.Text = App.Settings.AutoReleaseSecondsEffective.ToString();
            return;
        }

        var clamped = Math.Clamp(seconds, 5, 600);
        App.Settings.AutoReleaseSeconds = clamped;
        AutoReleaseBox.Text = clamped.ToString();
        if (clamped != seconds)
        {
            ActionText.Text = "自动交回时间按 5~600 秒算";
        }
    }

    /// <summary>「抓一帧」之后要不要跳资源管理器。立刻生效，不用等保存——下一张就按它走。</summary>
    private void OnShotFolderChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.OpenShotFolder = ShotFolderCheck.IsChecked == true;
    }

    private void OnAspectCheckChanged(object sender, RoutedEventArgs e)    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.LockAspect = AspectCheck.IsChecked == true;
        _displayLayoutDirty = true;
        FillCheck.IsEnabled = App.Settings.LockAspect && (App.Settings.AdaptiveScale || FixedDesktopSize is null);
        if (!App.Settings.LockAspect)
        {
            FillCheck.IsChecked = false;
        }

        RelayoutSurface();
    }

    private void OnFillCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.FillScreen = FillCheck.IsChecked == true;
        _displayLayoutDirty = true;
        RelayoutSurface();
    }

    /// <summary>
    /// 省内存：只有「收进托盘 60 秒后释放画面」这样一个开关。
    /// 16 位色深和关远端壁纸都试过——对本地子会话的画面缓冲几乎没影响（实测 ±5 MB、壁纸照画），
    /// 所以没做成开关，别给人一个按了没用的东西。
    /// </summary>
    private void OnAlwaysAdminChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        // 这里只改内存里的开关，建/删任务留给「保存」那一下：
        // 建任务要管理员权限，失败还得能退回去，别在勾选瞬间就把系统改了。
        App.Settings.AlwaysAdmin = AlwaysAdminCheck.IsChecked == true;
    }

    private void OnMemoryOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.ReleaseSurfaceOnTray = ReleaseCheck.IsChecked == true;
    }

    /// <summary>
    /// 登录时自动在后台启动：勾选只改内存里的开关，建/删任务留给「保存」——
    /// 建任务要管理员权限，失败还得能退回去，别在勾选那一下就把系统改了。
    /// </summary>
    private void OnBackgroundCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.BackgroundOnLogon = BackgroundCheck.IsChecked == true;
    }

    private void OnAdaptiveCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        App.Settings.AdaptiveScale = AdaptiveCheck.IsChecked == true;
        _displayModeDirty = true;
        SyncSurfaceOptionStates();
        UpdateSurfaceLayout();
        _ = ApplyDisplayModeAsync();
        ShowResolutionHint();
    }

    private void OnResolutionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || SettingsPane.Visibility != Visibility.Visible)
        {
            return;
        }

        var tag = (ResCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        App.Settings.DesktopSize = tag;
        _displayModeDirty = true;

        SyncSurfaceOptionStates();
        UpdateSurfaceLayout();
        _ = ApplyDisplayModeAsync();
        ShowResolutionHint();
    }

    /// <summary>选固定档位时告诉用户当前实际在跑多大，窗口放不下会等比降级。</summary>
    private void ShowResolutionHint()
    {
        if (App.Settings.AdaptiveScale)
        {
            var (aw, ah) = FixedDesktopSize ?? (1920, 1080);
            ActionText.Text = $"自适应缩放：会话固定 {aw}×{ah}，窗口怎么变都不重设";
            return;
        }

        if (FixedDesktopSize is not (var fw, var fh))
        {
            ActionText.Text = "画面分辨率：跟随窗口";
            return;
        }

        var slot = SlotPixels();
        var scale = Math.Min(1.0, Math.Min((double)slot.W / fw, (double)slot.H / fh));
        ActionText.Text = scale < 0.999
            ? $"窗口放不下 {fw}×{fh}，现在按 {Math.Round(fw * scale)}×{Math.Round(fh * scale)} 跑；拉大窗口会自动补满"
            : $"画面分辨率：{fw}×{fh}";
    }

    private int _displayToken;

    /// <summary>
    /// 切缩放模式 / 换分辨率档位时统一走这里。顺序很关键：
    /// 先在"不缩放"的状态下把会话分辨率定好，等它重排落定，再打开客户端缩放，
    /// 最后逼一次整窗重绘。反过来的话客户端会在旧帧上只补画脏区，画面就定格了。
    /// </summary>
    private async Task ApplyDisplayModeAsync()
    {
        var token = ++_displayToken;
        if (_surface is null || !_surface.IsConnected)
        {
            return;
        }

        _surface.DisableAdaptive();
        ApplyDesktopSize();

        await Task.Delay(360);
        if (token != _displayToken || _surface is null || !_surface.IsConnected)
        {
            return;
        }

        if (App.Settings.AdaptiveScale)
        {
            _surface.EnableAdaptive();
        }

        _surface.ForceRepaint();
        ApplySurfaceClip();
    }

    /// <summary>
    /// 定会话分辨率：选固定档位就用档位尺寸，但窗口放不下时按比例缩到能放得下的最大值
    /// （mstscax 在子会话模式下没法把大画面缩进小控件，会话一旦比控件大就只会露左上角）。
    /// </summary>
    private void ApplyDesktopSize()
    {
        if (_surface is null)
        {
            return;
        }

        // 自适应缩放：会话钉在一个档位（下拉选的，没选就是 1920×1080），
        // 窗口多大都不再改它，画面交给 RDP 客户端缩放。
        if (App.Settings.AdaptiveScale)
        {
            var (aw, ah) = FixedDesktopSize ?? (1920, 1080);
            _surface.ResizeDesktop(aw, ah);
            return;
        }

        var slot = SlotPixels();
        if (FixedDesktopSize is (var fw, var fh))
        {
            var scale = Math.Min(1.0, Math.Min((double)slot.W / fw, (double)slot.H / fh));
            _surface.ResizeDesktop((int)Math.Round(fw * scale), (int)Math.Round(fh * scale));
            return;
        }

        _surface.ResizeDesktop(slot.W, slot.H);
    }

    /// <summary>画面格子当前的像素尺寸（物理像素）。</summary>
    private (int W, int H) SlotPixels()
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(SurfaceSlot);
        return ((int)Math.Round(SurfaceSlot.ActualWidth * dpi.DpiScaleX),
                (int)Math.Round(SurfaceSlot.ActualHeight * dpi.DpiScaleY));
    }

    /// <summary>选了固定分辨率，锁定比例和铺满就没意义了，灰掉避免误会。</summary>
    private void SyncSurfaceOptionStates()
    {
        // 自适应缩放时比例/铺满只影响显示框，永远可用；
        // 1:1 模式下选了固定档位，这两个就没意义了。
        var usable = App.Settings.AdaptiveScale || FixedDesktopSize is null;
        AspectCheck.IsEnabled = usable;
        FillCheck.IsEnabled = usable && App.Settings.LockAspect;
    }

    private void SelectResolutionItem(string tag)
    {
        foreach (var item in ResCombo.Items)
        {
            if (item is ComboBoxItem c && (c.Tag as string) == tag)
            {
                ResCombo.SelectedItem = c;
                return;
            }
        }

        ResCombo.SelectedIndex = 0;
    }

    private bool _savingSettings;

    private async void OnSettingsSave(object sender, RoutedEventArgs e)
    {
        if (_savingSettings || _settingsBackup == null) return;
        _savingSettings = true;
        try
        {
            CommitAutoReleaseSeconds();
            var settings = App.Settings.Clone();
            settings.AutoPictureInPicture = AutoPipCheck.IsChecked == true;
            settings.AlwaysAdmin = AlwaysAdminCheck.IsChecked == true;
            settings.BackgroundOnLogon = BackgroundCheck.IsChecked == true;
            if (settings.AlwaysAdmin && settings.BackgroundOnLogon)
            {
                settings.BackgroundOnLogon = await ShowModalAsync(
                    "选择登录时的启动方式", "后台常驻和永久管理员权限都使用最高权限。登录时要在托盘待命，还是打开控制台？",
                    "后台常驻", "打开控制台");
                settings.AlwaysAdmin = !settings.BackgroundOnLogon;
            }

            var password = SessionPasswordBox.Password;
            if (password != settings.SessionPassword)
            {
                settings.SessionPassword = password;
                if (password != settings.SessionPassword)
                {
                    ShowError("保存失败", "无法加密分身密码，原有设置已保留。");
                    return;
                }
            }

            var old = _settingsBackup;
            var launchChanged = old.BackgroundOnLogon != settings.BackgroundOnLogon ||
                                old.AlwaysAdmin != settings.AlwaysAdmin;
            if (launchChanged && !_elevated)
            {
                // 两种启动模式都先提权，再切换任务。取消 UAC 时保留原任务和设置。
                if (!settings.Save()) { ShowError("未能保存设置", "请检查 ui.json 是否可写。"); return; }
                if (!RunElevated("--apply-launch"))
                {
                    old.Save();
                    App.Settings.CopyFrom(old);
                    ResetLaunchChecks(old);
                }
                return;
            }

            if (launchChanged && !ApplyLaunchTasks(settings))
            {
                ResetLaunchChecks(settings);
                return;
            }

            if (!settings.Save())
            {
                if (launchChanged) ApplyLaunchTasks(old);
                ResetLaunchChecks(old);
                ShowError("未能保存设置", "请检查 ui.json 是否可写。");
                return;
            }

            App.Settings.CopyFrom(settings);
            _autoTakeover = settings.AutoTakeover;
            if (_surface != null) _surface.Password = password;
            CloseSettings();
            ActionText.Text = "设置已保存";
            if (old.BackgroundOnLogon && !settings.BackgroundOnLogon && !settings.AlwaysAdmin)
                await AskStopBackgroundAsync();
        }
        finally { _savingSettings = false; }
    }

    private void ResetLaunchChecks(UiSettings settings)
    {
        AlwaysAdminCheck.IsChecked = settings.AlwaysAdmin;
        BackgroundCheck.IsChecked = settings.BackgroundOnLogon;
    }

    // 先建后删，失败时只撤销本次新建的任务，不能把原来的登录方式一起丢掉。
    private bool ApplyLaunchTasks(UiSettings settings)
    {
        var hadBackground = BackgroundLaunch.IsInstalled();
        var hadAdmin = AdminLaunch.IsInstalled();
        try
        {
            if (!_elevated) throw new InvalidOperationException("需要管理员权限。");
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("未找到控制台程序。");
            if (settings.BackgroundOnLogon && !hadBackground) BackgroundLaunch.Install(exe);
            if (settings.AlwaysAdmin && !hadAdmin) AdminLaunch.Install(exe);
            if (settings.BackgroundOnLogon && !BackgroundLaunch.IsInstalled() ||
                settings.AlwaysAdmin && !AdminLaunch.IsInstalled())
                throw new InvalidOperationException("新登录任务未就绪。");
            if (!settings.BackgroundOnLogon && hadBackground) BackgroundLaunch.Uninstall();
            if (!settings.AlwaysAdmin && hadAdmin) AdminLaunch.Uninstall();
            if (BackgroundLaunch.IsInstalled() != settings.BackgroundOnLogon ||
                AdminLaunch.IsInstalled() != settings.AlwaysAdmin)
                throw new InvalidOperationException("登录任务与设置不一致。");
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                if (!hadAdmin && AdminLaunch.IsInstalled()) AdminLaunch.Uninstall();
                if (!hadBackground && BackgroundLaunch.IsInstalled()) BackgroundLaunch.Uninstall();
            }
            catch (Exception cleanup) { App.Log("回退登录任务失败：" + cleanup.Message); }
            settings.BackgroundOnLogon = BackgroundLaunch.IsInstalled();
            settings.AlwaysAdmin = AdminLaunch.IsInstalled();
            ShowError("未能更新登录任务", ex.GetBaseException().Message);
            return false;
        }
    }

    /// <summary>
    /// 自启动刚关掉：现在这个还在这儿跑着，问一句要不要顺手停掉。
    /// 停下来就等于退出（会话一起注销），所以默认停在「留着继续跑」。
    /// </summary>
    private async Task AskStopBackgroundAsync()
    {
        var choice = await ShowModalChoiceAsync(
            "现在把后台服务关掉吗？",
            "登录自启动已经关了，但这次打开的这个还在这儿跑。现在关掉就等于退出 AgentDesk："
            + "会话注销、agent 停工，以后要再用得双击图标重新打开。",
            SymbolRegular.Warning24,
            ("留着继续跑", "keep", true),
            ("现在就关", "close", false));

        if (choice != "close")
        {
            return;
        }

        IsEnabled = false;
        _timer.Stop();
        App.Exiting = true;
        if (!await ShutdownAgentAsync("正在关闭后台服务…")) return;
        _forceClose = true;
        Close();
    }

    /// <summary>
    /// 关抽屉。只有真动过画面相关的项才重排 / 重设会话分辨率，
    /// 否则只把被抽屉盖住的那条露出来，画面本身一点不动——以前无条件切一遍缩放，正好白闪两下。
    /// </summary>
    private void CloseSettings()
    {
        SettingsPane.Visibility = Visibility.Collapsed;
        SessionPasswordBox.Clear();
        _settingsBackup = null;

        var mode = _displayModeDirty;
        var layout = _displayLayoutDirty;
        _displayModeDirty = false;
        _displayLayoutDirty = false;

        if (mode)
        {
            RelayoutSurfaceDeferred();
            _ = ApplyDisplayModeAsync();
            return;
        }

        if (layout)
        {
            UpdateSurfaceLayout();
        }

        // 抽屉收起后裁剪区要还回去；参数没变时 SetClipRect 自己会跳过，不会连带重绘。
        ApplySurfaceClip();
    }

    private void OnSettingsCancel(object sender, RoutedEventArgs e)
    {
        if (_savingSettings) return;
        if (_settingsBackup is not null)
        {
            App.Settings.CopyFrom(_settingsBackup);
            App.ApplyTheme();
            _autoTakeover = App.Settings.AutoTakeover;
            ApplyButtonIcons();
            _badgeOn = App.Settings.BadgeOn;
            BadgeItem.IsChecked = _badgeOn;
            UpdateBadge();
        }

        // 回滚后画面按"改回原样"的标脏情况走：没动过画面项就完全不动，动过才重设。
        CloseSettings();
        ActionText.Text = "设置已取消";
    }
}
