using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using AgentDesk.Session.Interop;

namespace AgentDesk.Session.Viewer;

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

/// <summary>
/// 远程桌面 ActiveX 控件（MsRdpClient10，非脚本化版本）。
/// 用 CLSID 字符串宿主可以直接拿到 COM 对象，不需要类型库或 AxImp。
/// </summary>
internal sealed class RdpControl : AxHost
{
    /// <summary>MsRdpClient10 的 CLSID。</summary>
    public const string Clsid = "A0C63C30-F08D-4AB4-907C-34905D770C7D";

    public RdpControl() : base(Clsid)
    {
    }

    public object? Ocx => GetOcx();
}

/// <summary>
/// 承载子会话画面的窗口。
/// <para>
/// 子会话不能凭空创建，只能由"现有会话里的 RDP 控件 + ConnectToChildSession"产生，
/// 所以这个窗口是会话存在的载体，不能随手销毁。
/// </para>
/// </summary>
public sealed class RdpHostWindow : Form
{
    private RdpControl? _rdp;

    /// <summary>日志出口。</summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// 这个窗口永远不抢前台。RDP 控件连上子会话后会顺手把自己激活成前台窗口，
    /// 那样本机键盘就被它吃掉、控制台再也收不到输入，用户会觉得"点不进去"。
    /// </summary>
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            return cp;
        }
    }

    public RdpHostWindow()
    {
        Text = "AgentDesk · 会话画面";

        // 这个窗口只是会话的载体：画面由子会话内的 Agent 抓帧、在控制台里显示，
        // 所以它不该出现在桌面上，也不该占任务栏和 Alt+Tab。
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);

        ClientSize = new Size(1024, 576);
        BackColor = Color.Black;
    }

    // 后台待命只需要 Form 的 STA 消息循环，建立连接时才加载 ActiveX。
    private RdpControl EnsureViewer()
    {
        if (_rdp != null) return _rdp;
        var control = new RdpControl { Dock = DockStyle.Fill, BackColor = Color.Black };
        try
        {
            Controls.Add(control);
            control.CreateControl();
            return _rdp = control;
        }
        catch
        {
            control.Dispose();
            throw;
        }
    }

    internal void ReleaseViewer()
    {
        if (_rdp is not { } control) return;
        _rdp = null;
        try
        {
            control.Dispose();
            Log?.Invoke("已释放 Host RDP 控件");
        }
        catch (Exception ex)
        {
            Log?.Invoke("释放 Host RDP 控件失败：" + ex.GetBaseException().Message);
        }
    }

    public IntPtr ControlHandle => _rdp is { IsHandleCreated: true } control ? control.Handle : IntPtr.Zero;

    /// <summary>已连接或连接中，此时不能再发起 Connect。</summary>
    public bool IsConnected
    {
        get
        {
            try
            {
                var ocx = _rdp?.Ocx;
                if (ocx is null)
                {
                    return false;
                }

                // COM 返回的是 VT_I2/VT_I4，不是 VT_BOOL，必须转换后比较。
                var state = Get(ocx, "Connected");
                return Convert.ToInt32(state, System.Globalization.CultureInfo.InvariantCulture) is 1 or 2;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 连接本机子会话。必须在 UI 线程调用。
    /// </summary>
    /// <param name="domain">登录域/机器名，留空用当前进程用户的域。</param>
    /// <param name="userName">登录用户名，留空用当前进程用户。</param>
    /// <param name="password">登录密码；留空则退回系统凭据框（后台窗口上没人能看见它）。</param>
    public void ConnectToChildSession(int desktopWidth, int desktopHeight, string? domain = null, string? userName = null, string? password = null)
    {
        var control = EnsureViewer();
        var ocx = control.Ocx ?? throw new InvalidOperationException("RDP 控件未初始化（COM 对象为空）。");

        Set(ocx, "Server", "localhost");
        Set(ocx, "DesktopWidth", desktopWidth);
        Set(ocx, "DesktopHeight", desktopHeight);
        Set(ocx, "ColorDepth", 32);
        Set(ocx, "ConnectingText", "正在创建子会话…");
        Set(ocx, "DisconnectedText", "子会话已断开");
        Log?.Invoke($"基本属性已设置，Server=localhost {desktopWidth}x{desktopHeight}");

        // 隐藏连接只负责维持桌面，不接管主会话的键鼠焦点。
        Step("GrabFocusOnConnect", () =>
        {
            var advanced = Get(ocx, "AdvancedSettings7") ?? Get(ocx, "AdvancedSettings2");
            if (advanced is not null)
            {
                Set(advanced, "GrabFocusOnConnect", false);
            }
        });

        Step("AdvancedSettings", () =>
        {
            object? advanced = null;
            try
            {
                advanced = Get(ocx, "AdvancedSettings7");
            }
            catch (Exception)
            {
                // 旧版本控件没有 AdvancedSettings7，回退到 AdvancedSettings2。
            }

            advanced ??= Get(ocx, "AdvancedSettings2");
            if (advanced is null)
            {
                return;
            }

            Set(advanced, "RDPPort", 3389);
            Set(advanced, "EnableCredSspSupport", true);
            Set(advanced, "EnableWindowsKey", 1);
            // 与控制台一致，连接前开启 SmartSizing 会导致部分控件立即断开。
            Set(advanced, "SmartSizing", false);
        });

        // 连 localhost 时控件会去要凭据。用户名可以先填上；密码有就主动送进去。
        // 这一段必须放在 Connect 之前：控件一旦开始连，凭据就定死了。
        PreFillCredentials(ocx, domain, userName);
        var hasPassword = ApplyPassword(ocx, password);

        // 没有密码时必须让系统的凭据框能弹出来，否则控件会拿当前令牌硬试、试不通就把状态打回 0。
        // 但这个窗口摆在屏幕外，那个框等于没人能看见——所以正常部署一定要有密码。
        // 这个属性不是所有控件版本都有（实测 MsRdpClient10 上就是 DISP_E_UNKNOWNNAME），
        // 所以走 Step：设不上也不能让整条连接断在这儿。
        Step("PromptForCredentials", () => Set(ocx, "PromptForCredentials", !hasPassword));

        // 这是必需属性，失败时不能退化成普通的 localhost 远程桌面连接。
        if (ocx is not IMsRdpExtendedSettings extended)
        {
            throw new InvalidOperationException("控件不支持 IMsRdpExtendedSettings，无法设置 ConnectToChildSession。");
        }

        object connectToChildSession = true;
        extended.SetProperty("ConnectToChildSession", ref connectToChildSession);
        control.Enabled = false;
        Invoke(ocx, "Connect");
        Log?.Invoke("已发起 ConnectToChildSession");

        // RDP 控件连上后会抓鼠标捕获；这个窗口在屏幕外，捕获住就等于把本机鼠标"吞"了。
        // 放到消息队列里释放，确保是在创建它的那个线程上执行。
        BeginInvoke(new Action(() =>
        {
            ReleaseCapture();
            Log?.Invoke("已释放鼠标捕获");
        }));
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    /// <summary>
    /// 给控件的凭据框预填用户名。RDP 控件没有"只填用户名"的开关，
    /// 但 UserName / Domain 是连接前就能设的，控件弹框时会带出来。
    /// </summary>
    private void PreFillCredentials(object ocx, string? domain, string? userName)
    {
        try
        {
            var user = string.IsNullOrWhiteSpace(userName) ? Environment.UserName : userName!;
            var dom = string.IsNullOrWhiteSpace(domain) ? Environment.UserDomainName : domain!;
            if (string.IsNullOrWhiteSpace(dom) || dom == user)
            {
                dom = Environment.MachineName;
            }

            Set(ocx, "Domain", dom);
            Set(ocx, "UserName", user);
            Log?.Invoke($"凭据已预填 {dom}\\{user}");
        }
        catch (Exception ex)
        {
            Log?.Invoke("预填凭据失败：" + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 把子会话密码送进 RDP 控件。mstscax 收密码的路子有好几条
    /// （顶层 ClearTextPassword、AdvancedSettings2/7、NonScriptable），
    /// 不同版本认的对象不一样，所以都试一遍，写进去一处就够。
    /// </summary>
    private bool ApplyPassword(object ocx, string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            // 同一控件可能复用于下一次登录。删除密码后须清掉控件内的旧凭据。
            try { Invoke(ocx, "ResetPassword"); } catch { }
            password = string.Empty;
        }

        var written = 0;
        object?[] targets =
        {
            ocx,
            Get(ocx, "AdvancedSettings2"),
            Get(ocx, "AdvancedSettings7"),
            Get(ocx, "NonScriptable"),
        };

        foreach (var target in targets)
        {
            if (target is null)
            {
                continue;
            }

            try
            {
                target.GetType().InvokeMember(
                    "ClearTextPassword", BindingFlags.SetProperty, null, target, new object[] { password });
                written++;
            }
            catch
            {
                // 这个对象不认 ClearTextPassword，换下一个。
            }
        }

        if (password.Length == 0) return false;
        Log?.Invoke(written > 0
            ? $"已带上子会话密码（写入 {written} 处）"
            : "密码没能写进控件，退回凭据框");
        return written > 0;
    }

    /// <summary>
    /// 逐项设置属性，单项失败只记日志，不中断整个连接流程。
    /// （不同 Windows 版本的 RDP 控件暴露的属性集合并不一致。）
    /// </summary>
    private void Step(string name, Action action)
    {
        try
        {
            action();
            Log?.Invoke("属性 OK：" + name);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"属性跳过：{name}（{ex.GetBaseException().Message}）");
        }
    }

    /// <summary>
    /// 断开自己的 RDP 连接，把画面让给控制台。必须在 UI 线程调用。
    /// <para>
    /// 一个子会话同时只接受一个 RDP 客户端：Host 连着的时候控制台再连，
    /// 控件会停在 Connecting 然后以"内部错误"退出（现场 <c>ExtendedDisconnectReason=0</c>），
    /// 无限重试也连不上。这里只是断开，不注销会话——会话转成 Disconnected 还在，
    /// Agent 继续在里头干活，控制台随后就能接上同一个会话。
    /// </para>
    /// </summary>
    public bool Disconnect()
    {
        try
        {
            var ocx = _rdp?.Ocx;
            if (ocx is null)
            {
                return false;
            }

            Invoke(ocx, "Disconnect");
            Log?.Invoke("已断开 Host 的 RDP 控件（画面让给控制台，会话保留）");
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke("断开 Host 的 RDP 控件失败：" + ex.GetBaseException().Message);
            return false;
        }
    }

    /// <summary>
    /// 屏蔽 / 放开本机鼠标键盘进入子会话。
    /// <para>必须在提权进程内调用：普通权限进程改不了提权进程的窗口（UIPI 返回 ERROR_ACCESS_DENIED）。</para>
    /// </summary>
    public bool SetInputBlocked(bool blocked)
    {
        var handle = ControlHandle;
        if (handle == IntPtr.Zero) return false;
        var input = NativeMethods.FindInputCaptureWindow(handle);
        if (input == IntPtr.Zero)
        {
            Log?.Invoke("找不到 Input Capture Window，输入状态未改变");
            return false;
        }

        NativeMethods.EnableWindow(input, !blocked);
        var actualEnabled = NativeMethods.IsWindowEnabled(input);
        Log?.Invoke($"Input Capture Window 0x{input.ToInt64():X} 请求 enabled={!blocked}，实测 enabled={actualEnabled}");
        return actualEnabled == !blocked;
    }

    /// <summary>
    /// 抓一张画面。
    /// <para>用 PW_RENDERFULLCONTENT 走 DWM 合成，窗口被遮挡或最小化也能拿到内容。</para>
    /// </summary>
    public Bitmap? Snapshot()
    {
        var handle = ControlHandle;
        if (_rdp == null || handle == IntPtr.Zero) return null;
        var width = _rdp.Width;
        var height = _rdp.Height;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        var hdc = graphics.GetHdc();
        try
        {
            if (!NativeMethods.PrintWindow(handle, hdc, NativeMethods.PW_RENDERFULLCONTENT))
            {
                return null;
            }
        }
        finally
        {
            graphics.ReleaseHdc(hdc);
        }

        return bitmap;
    }

    private static void Set(object target, string name, object value)
    {
        target.GetType().InvokeMember(
            name,
            BindingFlags.SetProperty,
            binder: null,
            target: target,
            args: new[] { value },
            culture: System.Globalization.CultureInfo.InvariantCulture);
    }

    private static object? Get(object target, string name)
    {
        try
        {
            return target.GetType().InvokeMember(
                name,
                BindingFlags.GetProperty,
                binder: null,
                target: target,
                args: null,
                culture: System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void Invoke(object target, string name)
    {
        target.GetType().InvokeMember(
            name,
            BindingFlags.InvokeMethod,
            binder: null,
            target: target,
            args: null,
            culture: System.Globalization.CultureInfo.InvariantCulture);
    }
}
