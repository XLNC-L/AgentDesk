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

        // 「永久管理员权限」开着：这次要是被普通权限拉起来的（双击 exe、从托盘还原等），
        // 就借计划任务换成管理员身份重开一个自己，然后退出这次。
        // --from-task 是任务带进来的标记：被任务拉起来还不提权说明任务被改坏了，
        // 这时候再拉一次只会无限循环，宁可照普通权限继续。
        if (Settings.AlwaysAdmin
            && !AdminLaunch.IsElevated()
            && !e.Args.Any(arg => string.Equals(arg, "--from-task", StringComparison.OrdinalIgnoreCase))
            && AdminLaunch.IsInstalled())
        {
            if (AdminLaunch.TryRun())
            {
                Log("永久管理员权限开着：已通过计划任务以管理员身份重开，这次退出");
                Shutdown();
                return;
            }

            Log("永久管理员权限开着，但计划任务没拉起来，这次按普通权限打开");
        }

        // 控制台只允许一个。第二个进程起来时先敲一下门：老实例应声就把自己亮到前台，
        // 这边立刻退出。放在提权重开之后——那条路径是自己换身份，不该被当成"重复启动"拦掉。
        if (!SingleInstance.TryTakeOwnership())
        {
            Log("已经有一个控制台在跑：已叫它到前台，这次退出");
            Shutdown();
            return;
        }

        // 跟随系统时，系统在浅/深之间切换要跟着变。
        ApplicationThemeManager.Changed += (theme, _) =>
        {
            if (Settings.Theme == "system")
            {
                ApplyPalette(theme == ApplicationTheme.Light);
            }
        };

        // 权限不再另开一扇窗挡在前面：主窗口照常出来，缺权限的提示在窗口里讲。
        // 这样有权限的人看到的就是正常界面，一次都不用多点。
        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        // 后台常驻：窗口直接搬到屏幕外，托盘留图标，会话等 agent 第一条命令再建。
        if (e.Args.Any(arg => string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase)))
        {
            window.EnterBackgroundMode();
        }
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

    /// <summary>用户已经选了「退出并注销分身」，窗口正在拆：这之后再出错只落盘，别再弹窗拦着进程退出。</summary>
    internal static bool Exiting;

    private void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 界面线程炸了先落盘，不静默退出：控制台崩掉会让人以为会话也断了。
        Log("界面异常：" + e.Exception);

        if (Exiting)
        {
            e.Handled = true;
            return;
        }

        // 弹窗走主窗口那一套，和注销确认长得一样；窗口还没建出来才退回系统消息框。
        if (MainWindow is MainWindow window)
        {
            window.ShowError("AgentDesk 出错了", e.Exception.Message);
        }
        else
        {
            System.Windows.MessageBox.Show(e.Exception.Message, "AgentDesk 出错了",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }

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
