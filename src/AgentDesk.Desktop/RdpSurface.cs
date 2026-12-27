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

    /// <summary>连接半路断了：参数是客户端自己记的断开理由，给界面拿去说清楚。</summary>
    public event Action<string>? ConnectFailed;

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

    /// <summary>
    /// 子会话的登录密码（明文，只在内存里过一手，落盘由 <see cref="UiSettings"/> 做 DPAPI 加密）。
    /// 给了密码就不弹凭据框、连上直接进桌面；不给就退回原来的"预填用户名 + 弹框"。
    /// </summary>
    public string? Password { get; set; }

    /// <summary>观看模式下把控件禁掉，鼠标键盘就不会再落到子会话里。</summary>
    public void SetInputEnabled(bool enabled)
    {
        _control.Enabled = enabled;

        // 挡输入就靠这一句：把 ActiveX 宿主窗口禁用，Windows 会把 WS_DISABLED 传给
        // UIMainClass → UIContainerClass → IHWindowClass（Input Capture Window），
        // 键鼠消息根本到不了 RDP 客户端。2026-12-05 用 UIA 实测过两态：
        //   关观看：UIMainClass enabled=True、IHWindowClass enabled=True
        //   开观看：UIMainClass enabled=False、IHWindowClass enabled=False
        // 以前还额外设 EnableMouseInput / EnableKeyboardInput 两个 COM 属性，但那两个是只写的
        // （读回一律"不支持"），实测也没带来任何差别，就不再用它给自己一个假的安全感。
        var hwnd = _control.Handle;
        var stillEnabled = hwnd != IntPtr.Zero && IsWindowEnabled(hwnd);
        App.Log($"输入屏蔽 → {(!enabled ? "开" : "关")}（控件 HWND 实测 {(stillEnabled ? "可用" : "已禁用")}）");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    /// <summary>
    /// 运行期切换画面缩放方式。开着是自适应（画面跟着控件缩放，会话分辨率不动），
    /// 关掉是 1:1（画面像素和控件像素一比一，控件变了要靠 <see cref="ResizeDesktop"/> 跟上）。
    /// </summary>
    public void SetSmartSizing(bool enabled)
    {
        var ocx = _control.Ocx;
        if (ocx is null)
        {
            return;
        }

        // SmartSizing 挂在 AdvancedSettings2 上。以前这里优先用 AdvancedSettings7，
        // 而 7 上并没有这个属性，Set 又是静默吞异常的，结果就是日志写着
        // "自适应缩放已打开"，画面上依旧是 1:1 裁剪 + 滚动条。
        // 两个都写一遍，再回读一次，把真实生效值打进日志。
        var report = new List<string>();
        foreach (var name in new[] { "AdvancedSettings2", "AdvancedSettings7" })
        {
            var advanced = Get(ocx, name);
            if (advanced is null)
            {
                report.Add($"{name}=不存在");
                continue;
            }

            Set(advanced, "SmartSizing", enabled);
            report.Add($"{name}.SmartSizing={Get(advanced, "SmartSizing")?.ToString() ?? "读不到"}");
        }

        App.Log($"SmartSizing 设为 {enabled}：{string.Join("；", report)}");
    }

    /// <summary>
    /// 打开 RDP 客户端的缩放（隐藏属性 EnableZoom），配合 SmartSizing 才能让
    /// 固定分辨率的会话缩进任意尺寸的控件。连接成功之后再调，连接前调会连不上。
    /// </summary>
    public bool EnableAdaptive()
    {
        var ocx = _control.Ocx;
        if (ocx is null)
        {
            return false;
        }

        try
        {
            var zoom = (object)true;
            ((IMsRdpExtendedSettings)ocx).SetProperty("EnableZoom", ref zoom);
            SetSmartSizing(true);
            App.Log("自适应缩放已打开（EnableZoom + SmartSizing）");
            return true;
        }
        catch (Exception ex)
        {
            App.Log("打开自适应缩放失败：" + ex.Message);
            return false;
        }
    }

    public void DisableAdaptive()
    {
        SetSmartSizing(false);
    }

    /// <summary>
    /// 逼 RDP 客户端整幅重绘一次。
    /// <para>
    /// 切缩放模式、换会话分辨率之后，客户端只按脏区补画，剩下的部分还留着旧帧，
    /// 看起来就是画面被"定格"成一半新一半旧。把控件尺寸抖两像素再还原，
    /// 客户端会重新同步一次完整画面——这也是用户手动再拉一下窗口就能恢复的原因。
    /// </para>
    /// </summary>
    public void ForceRepaint()
    {
        try
        {
            var handle = HostHandle();
            if (handle == IntPtr.Zero || !GetClientRect(handle, out var client))
            {
                return;
            }

            var width = client.Right;
            var height = client.Bottom;
            if (width < 4 || height < 4)
            {
                return;
            }

            _control.SuspendLayout();
            _control.Dock = WinForms.DockStyle.None;
            _control.Bounds = new System.Drawing.Rectangle(0, 0, width - 2, height - 2);
            _control.ResumeLayout(true);
            System.Windows.Forms.Application.DoEvents();
            _control.Bounds = new System.Drawing.Rectangle(0, 0, width, height);
            RedrawWindow(handle, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwErase | RdwAllChildren | RdwUpdateNow);
            _control.Refresh();
        }
        catch (Exception ex)
        {
            App.Log("强制重绘失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 父级尺寸变了之后，强制把宿主窗口和 ActiveX 子窗口按真实像素区域重排一次。
    /// <para>
    /// 不能只信 WPF 的 ActualWidth：<see cref="WindowsFormsHost"/> 的 HWND 有时会落后一拍，
    /// 控件也还停在旧尺寸上，表现就是画面比边框大、被裁掉一角。这里直接问 user32
    /// 要宿主窗口的矩形和客户区，把两边都摆正。
    /// </para>
    /// </summary>
    public void ResyncBounds(System.Windows.FrameworkElement anchor)
    {
        try
        {
            var handle = HostHandle();
            if (handle == IntPtr.Zero || anchor.ActualWidth < 1 || anchor.ActualHeight < 1)
            {
                return;
            }

            // 1) 宿主窗口对齐到画面格子的矩形（物理像素）。
            //    这里锚的是外层格子而不是 Host 自己：Host 的尺寸可能还停在旧值上，
            //    拿它当参照会把错误尺寸固化下来。
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(anchor);
            var origin = anchor.PointToScreen(new System.Windows.Point(0, 0));
            var width = (int)Math.Round(anchor.ActualWidth * dpi.DpiScaleX);
            var height = (int)Math.Round(anchor.ActualHeight * dpi.DpiScaleY);

    
            var window = handle;
            GetWindowRect(window, out var before);
            GetClientRect(window, out var client);

            var placed = before.Left == (int)origin.X && before.Top == (int)origin.Y
                         && before.Right - before.Left == width && before.Bottom - before.Top == height;
            var sized = client.Right == width && client.Bottom == height
                        && _control.Width == width && _control.Height == height;

            // 已经在位就别再动：反复改 WinForms 尺寸会让 SurfaceSlot 一直在变，
            // SizeChanged 又被叫回来，日志里就成了一秒好几次 resync 的死循环。
            if (placed && sized)
            {
                return;
            }

            SetWindowPos(window, IntPtr.Zero, (int)origin.X, (int)origin.Y, width, height,
                SwpNoZOrder | SwpNoActivate);

            // 2) 控件按宿主真实客户区铺满（这里拿到的才是当前的像素尺寸）。
            if (!GetClientRect(window, out client) || client.Right < 1 || client.Bottom < 1)
            {
                return;
            }

            // WindowsFormsHost 的期望尺寸取自里面那个 WinForms 容器的实际大小，
            // 容器又被 Dock 夹在宿主客户区里——两边互相锁死，就成了"永远 834x468"。
            // 打破闭环的办法是先把容器按目标尺寸撑开，再让宿主重新量。
            var container = _control.Parent;
            if (container is not null && (container.Width != width || container.Height != height))
            {
                container.SuspendLayout();
                container.Dock = WinForms.DockStyle.None;
                container.Bounds = new System.Drawing.Rectangle(0, 0, width, height);
                container.ResumeLayout(true);
            }

            if (_control.Width != width || _control.Height != height)
            {
                _control.SuspendLayout();
                _control.Dock = WinForms.DockStyle.None;
                _control.Bounds = new System.Drawing.Rectangle(0, 0, width, height);
                _control.ResumeLayout(true);
            }

            Host.InvalidateMeasure();
            Host.InvalidateArrange();

            // 尺码是绕过 WPF 直接改的，RDP 控件不一定自己重画整块，
            // 补一次全窗口重绘，否则会留下一块没画到的透明区（透出桌面）。
            RedrawWindow(window, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwErase | RdwAllChildren | RdwUpdateNow);
            _control.Refresh();
        }
        catch (Exception ex)
        {
            App.Log("ResyncBounds 失败：" + ex.Message);
        }
    }

    /// <summary>画面宿主窗口，给输入钩子判断"这一下是不是真点在画面上"用。</summary>
    public IntPtr ScreenHandle => HostHandle();

    /// <summary>
    /// 宿主 HWND：WindowsFormsHost 的 Handle 是 protected 且反射拿不到，
    /// 改从 ActiveX 控件的父容器反查——那个容器就是 HwndHost 建出来的子窗口。
    /// </summary>
    private IntPtr HostHandle()
    {
        try
        {
            var parent = _control.Parent;
            if (parent is not null && parent.IsHandleCreated)
            {
                return parent.Handle;
            }
        }
        catch
        {
            // 落到下面的反射兜底。
        }

        var field = typeof(System.Windows.Interop.HwndHost).GetField(
            "handle", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(System.Windows.Interop.HwndHost).GetField(
                "_hwnd", BindingFlags.Instance | BindingFlags.NonPublic);
        return field?.GetValue(Host) is IntPtr handle ? handle : IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwErase = 0x0004;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr rect, IntPtr region, uint flags);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr region, bool redraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    /// <summary>
    /// 给宿主窗口设裁剪区域。HwndHost 是真窗口，WPF 的 ClipToBounds 管不到它：
    /// 铺满模式下窗口比画面区大，不裁的话窗口会直接盖到右侧设置抽屉上。
    /// </summary>
    public void SetClipRect(int x, int y, int width, int height, bool clip)
    {
        try
        {
            // 区域没变就别再调 SetWindowRgn：它带 redraw，每次都会让整幅画面重画一遍。
            // 设置抽屉开开关关时算出来的裁剪区常常一模一样，白白闪一下。
            if (_lastClip is { } last &&
                last.X == x && last.Y == y && last.Width == width && last.Height == height && last.Clip == clip)
            {
                return;
            }

            _lastClip = (x, y, width, height, clip);

            var handle = HostHandle();
            if (handle == IntPtr.Zero)
            {
                return;
            }

            if (!clip)
            {
                SetWindowRgn(handle, IntPtr.Zero, true);
                return;
            }

            if (!GetWindowRect(handle, out var rect))
            {
                return;
            }

            var left = Math.Max(x, rect.Left);
            var top = Math.Max(y, rect.Top);
            var right = Math.Min(x + width, rect.Right);
            var bottom = Math.Min(y + height, rect.Bottom);
            if (right <= left || bottom <= top)
            {
                return;
            }

            // SetWindowRgn 成功后区域归系统所有，不要自己删。
            SetWindowRgn(handle, CreateRectRgn(left - rect.Left, top - rect.Top, right - rect.Left, bottom - rect.Top), true);
        }
        catch (Exception ex)
        {
            App.Log("设置裁剪区域失败：" + ex.Message);
        }
    }

    private int _deskWidth;
    private int _deskHeight;

    /// <summary>上一次设过的裁剪区，参数一样就不再重复 SetWindowRgn。</summary>
    private (int X, int Y, int Width, int Height, bool Clip)? _lastClip;

    /// <summary>
    /// 让 RDP 会话按画面控件的实际像素换分辨率。
    /// 不换的话会话会一直停在连接时的 1920x1080，窗口一变大人就只看到 1:1 贴在左上角的
    /// 那块画面，右边和下边全空——看着就是"最大化铺不满"。
    /// </summary>
    public bool ResizeDesktop(int width, int height, int physicalWidth = 0, int physicalHeight = 0)
    {
        if (!IsConnected || width < 640 || height < 360)
        {
            return false;
        }

        // 只挡掉亚像素级的重复调用。以前留 48px 余量，结果窗口变了一点点会话还是旧尺寸，
        // 画面 1:1 贴在左上，右边和下边露黑/桌面最外一列被裁——看起来就是"没跟上"。
        if (Math.Abs(width - _deskWidth) < 2 && Math.Abs(height - _deskHeight) < 2)
        {
            return true;
        }

        // RDP 对奇数尺寸不友好，顺手对齐到偶数。
        width &= ~1;
        height &= ~1;

        try
        {
            var ocx = _control.Ocx;
            if (ocx is null)
            {
                return false;
            }

            ocx.GetType().InvokeMember("UpdateSessionDisplaySettings", BindingFlags.InvokeMethod, null, ocx,
                new object[]
                {
                    (uint)width, (uint)height,
                    (uint)(physicalWidth > 0 ? physicalWidth : width),
                    (uint)(physicalHeight > 0 ? physicalHeight : height),
                    0u, 100u, 100u
                });
            _deskWidth = width;
            _deskHeight = height;


            App.Log($"会话分辨率改为 {width}x{height}");
            return true;
        }
        catch (Exception ex)
        {
            App.Log("改会话分辨率失败：" + ex.Message);
            return false;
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
            _deskWidth = width;
            _deskHeight = height;
            Set(ocx, "Server", "localhost");
            Set(ocx, "DesktopWidth", width);
            Set(ocx, "DesktopHeight", height);

            // 32 位色深：本地子会话，16 位实测只省 3~5 MB、颜色还变硬，不值当。
            Set(ocx, "ColorDepth", 32);
            Set(ocx, "ConnectingText", "正在连接子会话…");
            Set(ocx, "DisconnectedText", "子会话已断开");

            var advanced = Get(ocx, "AdvancedSettings7") ?? Get(ocx, "AdvancedSettings2");
            if (advanced is not null)
            {
                Set(advanced, "RDPPort", 3389);
                Set(advanced, "EnableCredSspSupport", true);
                Set(advanced, "EnableWindowsKey", 1);

                // 位图持久化和磁盘缓存本来就是为「断线以后回来还能好看」准备的。
                // 控制台一直挂在同一块画面上，这两份缓存纯属白占内存，关掉。
                Set(advanced, "BitmapPersistence", 0);
                Set(advanced, "CachePersistenceActive", false);

                // 子会话里的声音不回传，省一条重定向通道。
                Set(advanced, "AudioRedirectionMode", 0);

                // 连接前不要碰 SmartSizing：实测在 ConnectToChildSession 之前把它设成 true，
                // RDP 刚连上就被踢回未连接（状态 2 → 0），根本连不上。
                // 缩放改成连接成功之后再打开，见 EnableAdaptive()。
                Set(advanced, "SmartSizing", false);
            }

            // 连 localhost 时，RDP 控件在本地凭据拿不到的情况下会弹系统的凭据框。
            // 那种框第一次见的人根本不知道该填哪个账号，所以把当前登录用户名预填进去，
            // 密码留空交给用户自己输——他只管粘密码，不用猜账号。
            PreFillCredentials(ocx);

            // 有存好的密码就自己送上去，连上直接进桌面；没有才弹框让人输。
            // 这一步必须在 Connect 之前——控件一旦开始连，凭据就定死了。
            var hasPassword = ApplyPassword(ocx);

            // 没有可用凭据时必须让我们看见那个框：默认行为是客户端自己拿当前令牌去试，
            // 试不通就把状态打回 0，界面上只剩一句「正在连接画面…」，人完全不知道要干什么。
            // 有密码就不弹了：弹出来反而挡住自动登录，人还得手动点掉。
            Set(ocx, "PromptForCredentials", !hasPassword);

            // 这一句是关键：不填服务器地址，直接连到本用户的子会话。
            var flag = (object)true;
            ((IMsRdpExtendedSettings)ocx).SetProperty("ConnectToChildSession", ref flag);

            ocx.GetType().InvokeMember("Connect", BindingFlags.InvokeMethod, null, ocx, null);
            WatchConnect(ocx);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 连接发起之后盯一会儿状态：连不上要能说清是为什么，
    /// 不能让界面永远只显示一句「正在连接画面…」。
    /// </summary>
    private void WatchConnect(object ocx)
    {
        _ = Task.Run(async () =>
        {
            var last = -1;
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(1000);
                var state = -1;
                try
                {
                    var value = Get(ocx, "Connected");
                    state = value is null ? -1 : Convert.ToInt32(value);
                }
                catch
                {
                    // 控件正在拆的时候读不到，下一轮再说。
                }

                if (state != last)
                {
                    App.Log($"RDP 状态 {last} → {state}");
                    last = state;
                }

                if (state == 1)
                {
                    return;
                }

                if (state == 0 && i >= 2)
                {
                    var why = DescribeDisconnect(ocx);
                    App.Log("RDP 连接没成：" + why);
                    ConnectFailed?.Invoke(why);
                    return;
                }
            }

            App.Log("RDP 30 秒没连上，状态停在 " + last + "：" + DescribeDisconnect(ocx));
        });
    }

    /// <summary>把客户端自己记的断开理由翻出来，别让人对着黑屏猜。</summary>
    private static string DescribeDisconnect(object ocx)
    {
        try
        {
            var raw = Get(ocx, "ExtendedDisconnectReason");
            var code = raw is null ? -1 : Convert.ToInt32(raw);

            // ExtendedDisconnectReason 是个小枚举，常见几个先翻成人话，其余给原值。
            var text = code switch
            {
                0 => "没有扩展原因",
                1 => "远程会话已被断开",
                2 => "远程会话被服务器踢掉（可能已有人在用这个会话）",
                3 => "凭据不对",
                4 => "登录超时",
                5 => "找不到服务器",
                _ => null,
            };

            try
            {
                var described = ocx.GetType().InvokeMember("GetErrorDescription",
                    BindingFlags.InvokeMethod, null, ocx, new object[] { 1, (uint)Math.Max(code, 0) });
                var message = described?.ToString();
                if (!string.IsNullOrWhiteSpace(message))
                {
                    text = text is null ? message : $"{text}（{message}）";
                }
            }
            catch
            {
                // 老版本没有这个方法，用上面翻好的。
            }

            return $"ExtendedDisconnectReason={code} {(text ?? "未翻译")}";
        }
        catch (Exception ex)
        {
            return "读断开原因失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 给系统的凭据框预填用户名。RDP 控件自己没有"只填用户名"的开关，
    /// 但 UserName / Domain 是连接前就能设的，控件弹框时会带出来。
    /// 密码坚决不填：那是用户自己的东西，也不该被我们托管。
    /// </summary>
    private void PreFillCredentials(object ocx)
    {
        try
        {
            var user = Environment.UserName;
            var domain = Environment.UserDomainName;
            if (string.IsNullOrWhiteSpace(domain) || domain == user)
            {
                domain = Environment.MachineName;
            }

            Set(ocx, "Domain", domain);
            Set(ocx, "UserName", user);
            App.Log($"凭据框预填用户名 {domain}\\{user}，密码留空");
        }
        catch (Exception ex)
        {
            App.Log("预填用户名失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 把保存的子会话密码送进 RDP 控件。mstscax 收密码的路子有好几条
    /// （顶层 ClearTextPassword、AdvancedSettings2/7、NonScriptable），
    /// 不同版本认的对象不一样，所以都试一遍，写进去一处就够。
    /// </summary>
    private bool ApplyPassword(object ocx)
    {
        if (string.IsNullOrEmpty(Password))
        {
            try { ocx.GetType().InvokeMember("ResetPassword", BindingFlags.InvokeMethod, null, ocx, null); }
            catch { /* 旧控件还会通过下方 ClearTextPassword 清空。 */ }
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
                    "ClearTextPassword", BindingFlags.SetProperty, null, target, new object[] { Password ?? string.Empty });
                written++;
            }
            catch
            {
                // 这个对象不认 ClearTextPassword，换下一个。
            }
        }

        if (string.IsNullOrEmpty(Password)) return false;
        App.Log(written > 0
            ? $"已带上保存的子会话密码（写入 {written} 处），这次不弹凭据框"
            : "保存的密码没能写进控件，退回弹凭据框手输");
        return written > 0;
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
        catch (Exception ex)
        {
            // 不同版本的 mstscax 属性多少有差异，缺哪个就当没有。
            _ = ex;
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
