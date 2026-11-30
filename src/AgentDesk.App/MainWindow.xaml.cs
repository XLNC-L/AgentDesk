using AgentDesk.Core.Contract;
using Microsoft.UI.Xaml;

namespace AgentDesk.App;

/// <summary>
/// P0 控制台：只通过 IPC 指挥 Host，自身不提权。
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly IpcClient _client = new();

    public MainWindow()
    {
        InitializeComponent();
        _ = RefreshStatusAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await RefreshStatusAsync();
    }

    private async void OnSnapshotClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(() => _client.Send<ResponseDto>(Commands.Snapshot), "画面已保存到：");
    }

    private async void OnBlockClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(
            () => _client.Send<ResponseDto>(Commands.SetInputBlock, new { blocked = true }),
            "输入已屏蔽。");
    }

    private async void OnLogoffClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(() => _client.Send<ResponseDto>(Commands.Logoff), "会话已注销。");
    }

    private async Task RefreshStatusAsync()
    {
        if (!IpcClient.IsHostRunning())
        {
            StatusText.Text = "Host 未运行。请先以管理员身份启动 AgentDesk.Host.exe。";
            return;
        }

        try
        {
            var status = await Task.Run(() => _client.Send<StatusDto>(Commands.Status));
            StatusText.Text = $"""
                状态：{status.State}
                子会话 id：{status.ChildSessionId}
                子会话能力：{(status.ChildSessionsEnabled ? "已开启" : "未开启")}
                输入屏蔽：{(status.InputBlocked ? "已屏蔽" : "已放开")}
                最近错误：{status.LastError ?? "无"}
                """;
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
            StatusText.Text = response.Ok
                ? successPrefix + (response.Message ?? string.Empty)
                : "失败：" + response.Message;
        }
        catch (Exception ex)
        {
            StatusText.Text = "命令失败：" + ex.Message;
        }
    }
}
