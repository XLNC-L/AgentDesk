using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using Wpf.Ui.Controls;

namespace AgentDesk.Desktop;

/// <summary>
/// 启动前的权限闸门：先讲清为什么需要管理员，再由用户主动点一下去提权。
/// 想靠清单里的 requireAdministrator 直接弹 UAC 的话，程序根本来不及解释；
/// 所以清单改成 asInvoker，由这扇窗口把"不给权限就不启动"说完整。
/// </summary>
public partial class ElevationWindow : FluentWindow
{
    public ElevationWindow()
    {
        InitializeComponent();
    }

    /// <summary>当前进程是不是已经带着管理员令牌。</summary>
    internal static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private void OnElevateClick(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            ShowError("找不到自身路径，没法提权重启。直接从资源管理器里再双击一次吧。");
            return;
        }

        ElevateButton.IsEnabled = false;
        try
        {
            var startInfo = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            Process.Start(startInfo);

            App.Log("已请求以管理员身份重启");
            DialogResult = true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 用户在 UAC 上点了「否」：什么都不做，把结果说清楚。
            App.Log("用户取消了 UAC，未启动分身");
            ShowError("已取消提权。没有管理员权限就建不出子会话，所以 AgentDesk 没有启动。");
        }
        catch (Exception ex)
        {
            App.Log("提权重启失败：" + ex);
            ShowError("提权失败：" + ex.Message);
        }
        finally
        {
            ElevateButton.IsEnabled = true;
        }
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
