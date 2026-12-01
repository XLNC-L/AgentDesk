using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace AgentDesk.Desktop;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log("未处理异常：" + args.ExceptionObject);
    }

    private void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 界面线程炸了先落盘，不静默退出：控制台崩掉会让人以为会话也断了。
        Log("界面异常：" + e.Exception);
        MessageBox.Show(e.Exception.Message, "AgentDesk 出错了", MessageBoxButton.OK, MessageBoxImage.Error);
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
