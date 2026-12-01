using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using WinForms = System.Windows.Forms;

namespace AgentDesk.Desktop;

/// <summary>
/// 直接按 CLSID 宿主 mstscax，不走类型库、不生成 AxImp，
/// 免得工程里多出一堆 Interop 程序集。属性访问用反射，扩展属性用 ComImport。
/// </summary>
internal sealed class RdpControl : AxHost
{
    public RdpControl() : base("A0C63C30-F08D-4AB4-907C-34905D770C7D")
    {
    }

    public object? Ocx => GetOcx();
}

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpExtendedSettings
{
    void SetProperty([MarshalAs(UnmanagedType.BStr)] string name, [MarshalAs(UnmanagedType.Struct)] ref object value);

    [return: MarshalAs(UnmanagedType.Struct)]
    object GetProperty([MarshalAs(UnmanagedType.BStr)] string name);
}

/// <summary>
/// 嵌进 WPF 内容区的 RDP 画面。
/// <para>
/// 和之前那个独立顶层窗口的 Surface 进程不一样：这里是一个真正的子控件，由
/// <see cref="WindowsFormsHost"/> 交给 WPF 布局排布，窗口移动/缩放时不会再和边框分家。
/// 输入也不用再转发——控件本身贴在画面上，鼠标键盘直接进子会话。
/// </para>
/// </summary>
internal sealed class RdpSurface : IDisposable
{
    private readonly RdpControl _control;

    public RdpSurface()
    {
        _control = new RdpControl { Dock = WinForms.DockStyle.Fill };
        Host = new WindowsFormsHost { Child = _control, Background = System.Windows.Media.Brushes.Black };
    }

    public WindowsFormsHost Host { get; }

    /// <summary>mstscax 的连接状态：0 未连接 / 1 已连接 / 2 正在连接 / 3 已断开。</summary>
    public int State
    {
        get
        {
            try
            {
                var value = Get(_control.Ocx, "Connected");
                return value is null ? 0 : Convert.ToInt32(value);
            }
            catch
            {
                return 0;
            }
        }
    }

    public bool IsConnected => State == 1;

    /// <summary>观看模式下把控件禁掉，鼠标键盘就不会再落到子会话里。</summary>
    public void SetInputEnabled(bool enabled)
    {
        _control.Enabled = enabled;
    }

    /// <summary>
    /// 父级尺寸/边距变了之后，强制把 ActiveX 子窗口按宿主客户区重排一次。
    /// AxHost 不认识 WPF 的布局，不推一把的话画面会停在旧位置（表现为"贴左上、右边黑"）。
    /// </summary>
    public void ResyncBounds()
    {
        try
        {
            var host = Host;
            if (host.ActualWidth < 1 || host.ActualHeight < 1)
            {
                return;
            }

            _control.SuspendLayout();
            _control.Dock = WinForms.DockStyle.None;
            _control.Bounds = new System.Drawing.Rectangle(
                0, 0, (int)Math.Max(1, host.ActualWidth), (int)Math.Max(1, host.ActualHeight));
            _control.Dock = WinForms.DockStyle.Fill;
            _control.ResumeLayout(true);
        }
        catch (Exception ex)
        {
            App.Log("ResyncBounds 失败：" + ex.Message);
        }
    }

    public bool Connect(int width, int height, out string? error)
    {
        error = null;
        var ocx = _control.Ocx;
        if (ocx is null)
        {
            error = "RDP 控件没创建出来（mstscax.dll 可能没注册）";
            return false;
        }

        try
        {
            Set(ocx, "Server", "localhost");
            Set(ocx, "DesktopWidth", width);
            Set(ocx, "DesktopHeight", height);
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

            // 这一句是关键：不填服务器地址，直接连到本用户的子会话。
            var flag = (object)true;
            ((IMsRdpExtendedSettings)ocx).SetProperty("ConnectToChildSession", ref flag);

            ocx.GetType().InvokeMember("Connect", BindingFlags.InvokeMethod, null, ocx, null);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Disconnect()
    {
        try
        {
            var ocx = _control.Ocx;
            ocx?.GetType().InvokeMember("Disconnect", BindingFlags.InvokeMethod, null, ocx, null);
        }
        catch
        {
            // 断开失败不影响关窗。
        }
    }

    private static object? Get(object? target, string property)
    {
        if (target is null)
        {
            return null;
        }

        try
        {
            return target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, null);
        }
        catch
        {
            return null;
        }
    }

    private static void Set(object target, string property, object value)
    {
        try
        {
            target.GetType().InvokeMember(property, BindingFlags.SetProperty, null, target, new[] { value });
        }
        catch
        {
            // 不同版本的 mstscax 属性多少有差异，缺哪个就当没有。
        }
    }

    public void Dispose()
    {
        Disconnect();
        try
        {
            if (Host.Child is not null)
            {
                Host.Child.Dispose();
                Host.Child = null;
            }
        }
        catch
        {
            // ignore
        }
    }
}
