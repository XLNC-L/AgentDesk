using Microsoft.UI.Xaml;

namespace AgentDesk.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) => LogCrash(args.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 没提权就不让进：宁可在门口说清楚，也不要进来后满屏"访问被拒绝"。
        if (!Elevation.IsElevated())
        {
            Elevation.ShowAdminRequired();
            Exit();
            return;
        }

        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception exception)
        {
            LogCrash(exception);
            throw;
        }
    }

    /// <summary>控制台没有控制台窗口，启动期异常只能落到文件里，否则表现就是"闪退无提示"。</summary>
    private static void LogCrash(Exception exception)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "app.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 日志写不进去也不能再抛，避免把崩溃原因盖掉。
        }
    }
}
