using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms.Integration;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace WpfRdpHost;

public partial class MainWindow : Window
{
    private readonly RdpControl _rdp = new();
    private readonly DispatcherTimer _status = new();
    private string _lastState = "";

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += (_, _) => _status.Stop();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var host = new WindowsFormsHost();
        _rdp.Dock = WinForms.DockStyle.Fill;
        host.Child = _rdp;
        SurfaceHost.Child = host;

        // AxHost 要等窗口句柄建出来才能拿 OCX，这里推迟一拍再连。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Connect()));

        _status.Interval = TimeSpan.FromMilliseconds(500);
        _status.Tick += (_, _) =>
        {
            var state = ReadState();
            if (state == _lastState)
            {
                return;
            }

            _lastState = state;
            StatusText.Text = $"  状态：{state}";
        };
        _status.Start();
    }

    private void Connect()
    {
        try
        {
            var ocx = _rdp.Ocx;
            if (ocx is null)
            {
                StatusText.Text = "  状态：COM 对象为空";
                return;
            }

            Set(ocx, "Server", "localhost");
            Set(ocx, "DesktopWidth", 2560);
            Set(ocx, "DesktopHeight", 1440);
            Set(ocx, "ColorDepth", 32);
            Set(ocx, "ConnectingText", "正在连接子会话…");
            Set(ocx, "DisconnectedText", "子会话已断开");

            var advanced = Get(ocx, "AdvancedSettings7") ?? Get(ocx, "AdvancedSettings2");
            if (advanced is not null)
            {
                Set(advanced, "RDPPort", 3389);
                Set(advanced, "EnableCredSspSupport", true);
                Set(advanced, "EnableWindowsKey", 1);
                Set(advanced, "SmartSizing", true);
            }

            var extended = (IMsRdpExtendedSettings)ocx;
            object flag = true;
            extended.SetProperty("ConnectToChildSession", ref flag);

            ocx.GetType().InvokeMember(
                "Connect", BindingFlags.InvokeMethod, null, ocx, null, CultureInfo.InvariantCulture);
            StatusText.Text = "  状态：已发起 ConnectToChildSession";
        }
        catch (Exception exception)
        {
            StatusText.Text = "  状态：连接失败 " + exception.GetBaseException().Message;
        }
    }

    private string ReadState()
    {
        try
        {
            var ocx = _rdp.Ocx;
            if (ocx is null)
            {
                return "无 OCX";
            }

            return Convert.ToInt32(Get(ocx, "Connected") ?? 0, CultureInfo.InvariantCulture) switch
            {
                0 => "未连接",
                1 => "已连接子会话",
                2 => "正在连接",
                3 => "已断开",
                _ => "其他",
            };
        }
        catch (Exception)
        {
            return "读取中";
        }
    }

    private static void Set(object target, string name, object value)
    {
        target.GetType().InvokeMember(
            name, BindingFlags.SetProperty, null, target, new[] { value }, CultureInfo.InvariantCulture);
    }

    private static object? Get(object target, string name)
    {
        return target.GetType().InvokeMember(
            name, BindingFlags.GetProperty, null, target, null, CultureInfo.InvariantCulture);
    }
}

[ComImport]
[Guid("302D8188-0052-4807-806A-362B628F9AC5")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpExtendedSettings
{
    void SetProperty(
        [In, MarshalAs(UnmanagedType.BStr)] string propertyName,
        [In, MarshalAs(UnmanagedType.Struct)] ref object value);

    [return: MarshalAs(UnmanagedType.Struct)]
    object GetProperty([In, MarshalAs(UnmanagedType.BStr)] string propertyName);
}
