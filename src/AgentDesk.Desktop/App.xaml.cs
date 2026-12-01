using System.IO;
using System.Windows;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace AgentDesk.Desktop;

public partial class App : System.Windows.Application
{
    public static UiSettings Settings { get; private set; } = new();

    /// <summary>主题换了（自己切或跟着系统变）时通知窗口刷一下跟主题绑不了的东西。</summary>
    public static event Action? ThemeApplied;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log("未处理异常：" + args.ExceptionObject);

        Settings = UiSettings.Load();
        ApplyTheme();

        // 跟随系统时，系统在浅/深之间切换要跟着变。
        ApplicationThemeManager.Changed += (theme, _) =>
        {
            if (Settings.Theme == "system")
            {
                ApplyPalette(theme == ApplicationTheme.Light);
            }
        };

        // 权限闸门：没有管理员就不建主窗口，先把原因讲清楚。
        if (!ElevationWindow.IsElevated())
        {
            Log("未提权启动，显示权限说明");
            var gate = new ElevationWindow();
            var elevated = gate.ShowDialog() == true;
            if (!elevated)
            {
                Shutdown();
            }

            // 提权的话新进程已经拉起来了，这一份到此为止。
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    /// <summary>按当前设置应用主题和色板。</summary>
    public static void ApplyTheme()
    {
        var theme = Settings.Theme switch
        {
            "light" => ApplicationTheme.Light,
            "dark" => ApplicationTheme.Dark,
            _ => ApplicationThemeManager.GetSystemTheme() == SystemTheme.Dark
                ? ApplicationTheme.Dark
                : ApplicationTheme.Light,
        };

        ApplicationThemeManager.Apply(theme, Wpf.Ui.Controls.WindowBackdropType.Mica, false);
        ApplyPalette(theme == ApplicationTheme.Light);
        ThemeApplied?.Invoke();
    }

    private static void ApplyPalette(bool light)
    {
        var app = Current;
        if (app is null)
        {
            return;
        }

        var palette = new ResourceDictionary
        {
            Source = new Uri(light ? "Palette.Light.xaml" : "Palette.Dark.xaml", UriKind.Relative),
        };

        var merged = app.Resources.MergedDictionaries;
        for (var index = 0; index < merged.Count; index++)
        {
            var source = merged[index].Source?.OriginalString ?? string.Empty;
            if (source.Contains("Palette.", StringComparison.OrdinalIgnoreCase))
            {
                merged[index] = palette;
                return;
            }
        }

        merged.Add(palette);
    }

    private void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 界面线程炸了先落盘，不静默退出：控制台崩掉会让人以为会话也断了。
        Log("界面异常：" + e.Exception);
        System.Windows.MessageBox.Show(e.Exception.Message, "AgentDesk 出错了",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        e.Handled = true;
    }

    internal static void Log(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "desktop.log"),
                $"{DateTime.Now:HH:mm:ss.fff}  {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响使用。
        }
    }
}
