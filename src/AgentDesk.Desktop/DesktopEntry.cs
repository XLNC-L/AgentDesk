namespace AgentDesk.Desktop;

internal static class DesktopEntry
{
    [STAThread]
    public static void Main()
    {
        // WPF 和嵌入的 WinForms RDP 控件必须在创建首个 HWND 前统一 DPI 模式。
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
