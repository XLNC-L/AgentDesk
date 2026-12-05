using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AgentDesk.Agent;

/// <summary>
/// 子会话桌面上的「agent 鼠标」：agent 每次把指针挪到哪儿、点在哪儿，那儿就亮一个洋红色圆环。
/// <para>
/// 只为一个目的——人看着画面时，能一眼知道 agent 正在动哪里，不用去翻命令回执。
/// 用分层窗口画，点击穿透、不抢焦点、不进任务栏。动作时亮一下，停手后不彻底消失，
/// 而是淡成一颗很淡的标记留在原地——人随时能看出 agent 最后一次停在哪，
/// 只有人接管或自己接管画面操作时才收起来。
/// </para>
/// <para>
/// 常驻在 Agent 进程里（Agent 本身就是长活着的），第一次用到时才起一个 STA 线程跑消息循环。
/// 起不来就当没有这个功能，绝不影响点击本身。
/// </para>
/// </summary>
internal static class PointerOverlay
{
    /// <summary>默认直径（子会话桌面像素）。80 在 2560×1440 上够醒目又不遮字。</summary>
    private const int DefaultSize = 80;

    private const int MinSize = 48;
    private const int MaxSize = 260;

    /// <summary>
    /// 停手后留下的那点淡影：255 是动作时的满亮，淡到这一个值就不再往下走。
    /// 38% 左右：控制台把画面缩到一半也认得出，又不至于一直抢眼睛。
    /// </summary>
    private const int ResidueAlpha = 96;

    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<Action> Pending = new();

    private static float _size = DefaultSize;
    private static bool _enabled = true;

    /// <summary>人正在接管时临时静音：不算用户关掉，交回后自动恢复原状。</summary>
    private static bool _muted;
    private static bool _started;
    private static bool _failed;
    private static IntPtr _handle;

    /// <summary>指示器窗口句柄；没起来时是 0。</summary>
    public static IntPtr Handle
    {
        get { lock (Gate) { return _handle; } }
    }

    public static int CurrentSize => (int)_size;

    /// <summary>列窗口、算 diff 时把自己摘出去——它不是 agent 改出来的界面。</summary>
    public static bool IsMine(IntPtr window) => window != IntPtr.Zero && window == Handle;

    /// <summary>调大小 / 开关（画中画时控制台会调大一点）。</summary>
    public static void Configure(int? size, bool? enabled)
    {
        lock (Gate)
        {
            if (size is { } s)
            {
                _size = Math.Clamp(s, MinSize, MaxSize);
            }

            if (enabled is { } e)
            {
                _enabled = e;
            }

            if (!_enabled)
            {
                // 回执说"关掉了"就得当场看不见：队列那一份只是兜底（UI 线程正在淡出时再收一次）。
                OverlayForm.Suppress();
                Hide();
                Enqueue(OverlayForm.FadeOutNow);
                return;
            }
        }

        EnsureStarted();

        // 开回来 / 改了尺寸：上一次停在哪儿就照着那个位置重新亮一颗淡影，人不用等 agent 再动一下才看得见。
        var current = (int)_size;
        Enqueue(() => OverlayForm.Resume(current));
    }

    /// <summary>
    /// 临时静音：人接管画面的时候把圈收掉，免得人自己动手时画面里还挂着 agent 的圈。
    /// 跟 <see cref="Configure"/> 里的开关不是一回事——那个是用户的选择，这个是接管期间的临时状态。
    /// </summary>
    public static void Mute(bool muted)
    {
        lock (Gate)
        {
            _muted = muted;
        }

        if (!muted)
        {
            // 交回给 agent：把刚才收起来的那颗淡影按原位置放回去，人一眼就知道 agent 停在哪儿。
            if (_enabled)
            {
                EnsureStarted();
                var current = (int)_size;
                Enqueue(() => OverlayForm.Resume(current));
            }

            return;
        }

        OverlayForm.Suppress();
        Hide();
        Enqueue(OverlayForm.FadeOutNow);
    }

    /// <summary>在桌面坐标 (x,y) 亮一下；<paramref name="click"/> 为真时多一下脉冲。</summary>
    public static void Mark(int x, int y, bool click)
    {
        if (!_enabled || _muted)
        {
            return;
        }

        EnsureStarted();
        var size = (int)_size;
        Enqueue(() => ShowAt(x, y, size, click));
    }

    private static void Enqueue(Action action)
    {
        if (_failed)
        {
            return;
        }

        Pending.Enqueue(action);
    }

    private static void EnsureStarted()
    {
        if (_started || _failed)
        {
            return;
        }

        lock (Gate)
        {
            if (_started || _failed)
            {
                return;
            }

            _started = true;
            var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() => RunLoop(ready))
            {
                IsBackground = true,
                Name = "AgentDesk 指针指示器",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(3));
        }
    }

    private static void RunLoop(ManualResetEventSlim ready)
    {
        try
        {
            var form = new OverlayForm();
            var handle = form.Handle;
            lock (Gate)
            {
                _handle = handle;
            }

            var pump = new System.Windows.Forms.Timer { Interval = 60 };
            pump.Tick += (_, _) =>
            {
                while (Pending.TryDequeue(out var action))
                {
                    try { action(); }
                    catch { /* 画不动就不画，别把 Agent 拖下水 */ }
                }

                form.Tick();
            };
            pump.Start();
            ready.Set();
            Application.Run();
        }
        catch (Exception ex)
        {
            lock (Gate)
            {
                _failed = true;
                _handle = IntPtr.Zero;
            }

            ready.Set();
            Warn("指针指示器起不来：" + ex.Message);
        }
    }

    /// <summary>指示器坏了不能影响点击，所以只在自己的一份小日志里留痕。</summary>
    private static void Warn(string message)
    {
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "agent");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "overlay.log"),
                $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            // 写不进去就算了
        }
    }

    private static void Hide()
    {
        if (_handle != IntPtr.Zero)
        {
            ShowWindow(_handle, SwHide);
        }
    }

    private static void ShowAt(int x, int y, int size, bool click)
    {
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        OverlayForm.Draw(_handle, x, y, size, click);
    }

    /// <summary>
    /// 指示圈此刻占的那块屏幕区域（比环本身放宽一点，盖住柔光）。
    /// 算画面指纹时要把这块挖掉：圈一直在动 alpha，不挖的话静止画面也会被判成"在动"。
    /// </summary>
    public static bool TryGetBounds(out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        return !_failed && _handle != IntPtr.Zero && OverlayForm.TryBounds(out bounds);
    }

    private const int SwHide = 0;
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    /// <summary>逼合成器马上出一帧——撤窗口那一瞬间的更新否则会被 RDP 吞掉，留下一个点。</summary>
    private static void FlushComposition()
    {
        try
        {
            DwmFlush();
        }
        catch
        {
            // 没有 dwmapi 就算了，不影响绘制
        }
    }

    /// <summary>
    /// 真正的画：一个分层窗口，自己把带 alpha 的位图贴上去（UpdateLayeredWindow），
    /// 这样环可以有半透明柔光，也不像 TransparencyKey 那样边缘锯齿。
    /// </summary>
    private sealed class OverlayForm : Form
    {
        // 显示时多重不透明度（0~255），淡出时一路降到 0 再隐藏
        private static int Alpha;
        private static bool Glowing;
        private static DateTime LastMarkAt = DateTime.MinValue;
        private static float Pulse = 1f;     // 1.0 正常，点击瞬间冲到 1.32（初值必须是 1，否则半径乘出来是 0，只剩中心点）
        private static DateTime PulseUntil = DateTime.MinValue;
        private static int LastX, LastY, LastSize;
        private static bool LastBright;

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            // 句柄建好就藏起来，等第一次 Mark 再显示
            ShowWindow(Handle, SwHide);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WsExLayered | WsExTransparent | WsExNoActivate | WsExToolWindow;
                return cp;
            }
        }

        private const int WsExTransparent = 0x00000020;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExLayered = 0x00080000;
        private const int WsExNoActivate = 0x08000000;

        public static void Draw(IntPtr handle, int x, int y, int size, bool click)
        {
            // 挪得够远才重新看底色：拖拽时每几步就来一次，逐帧抓屏没必要。
            var moved = !Glowing
                        || Math.Abs(x - LastX) > size / 2
                        || Math.Abs(y - LastY) > size / 2
                        || size != LastSize;
            if (moved)
            {
                LastBright = SampleBright(x, y, size);
            }

            LastX = x;
            LastY = y;
            LastSize = size;
            LastMarkAt = DateTime.UtcNow;
            Alpha = 255;
            Glowing = true;

            if (click)
            {
                Pulse = 1.32f;
                PulseUntil = DateTime.UtcNow.AddMilliseconds(160);
            }

            Render(handle);
        }

        /// <summary>关掉时把动画状态归零，别让下一帧淡出又画回来。</summary>
        public static void Suppress()
        {
            Glowing = false;
            Alpha = 0;
            Pulse = 1f;
        }

        /// <summary>
        /// 把淡影放回上一次停留的位置：接管结束、重新打开指示器、改尺寸都走这里。
        /// 底色可能已经换了（窗口搬走了、壁纸换了），所以重新采一次亮度。
        /// </summary>
        public static void Resume(int size)
        {
            var h = _handle;
            if (h == IntPtr.Zero || LastSize <= 0 || _muted)
            {
                return;
            }

            LastSize = size;
            LastBright = SampleBright(LastX, LastY, size);
            Pulse = 1f;
            if (!Glowing)
            {
                Glowing = true;
                Alpha = ResidueAlpha;
            }

            Render(h);
        }

        /// <summary>当场收干净：贴全透明 → 逼一帧 → 撤窗口 → 再逼一帧。</summary>
        public static void FadeOutNow()
        {
            try
            {
                var h = _handle;
                if (h == IntPtr.Zero)
                {
                    return;
                }

                Render(h);
                FlushComposition();
                ShowWindow(h, SwHide);
                FlushComposition();
            }
            catch
            {
                // 收不掉也不影响 agent 干活
            }
        }

        /// <summary>圈现在盖住的那块屏幕（含柔光与点击脉冲的最大外沿）。</summary>
        public static bool TryBounds(out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            if (!Glowing || Alpha <= 0)
            {
                return false;
            }

            var half = (int)Math.Ceiling(LastSize * 0.55f);
            bounds = new Rectangle(LastX - half, LastY - half, half * 2, half * 2);
            return true;
        }

        /// <summary>每 60 ms 推进一次动画：脉冲回落、1.4 秒后淡成常驻淡影（不会淡到看不见）。</summary>
        public void Tick()
        {
            if (!Glowing)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var changed = false;

            if (Pulse > 1.001f)
            {
                Pulse = now < PulseUntil
                    ? Pulse
                    : Math.Max(1f, Pulse - 0.06f);
                changed = true;
            }

            var idle = now - LastMarkAt;
            if (idle > TimeSpan.FromMilliseconds(1400) && Alpha > ResidueAlpha)
            {
                Alpha = Math.Max(ResidueAlpha, Alpha - 51);
                changed = true;
            }

            if (changed)
            {
                Render(Handle);
            }
        }

        private static void Render(IntPtr handle)
        {
            var size = LastSize;
            using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                var center = size / 2f;
                var radius = size * 0.30f * Pulse;
                var alpha = Alpha;

                // 淡影状态（停手之后常驻的那颗）：去掉柔光和薄雾、环收细一圈，
                // 只留「agent 停在这儿」这一个信息，别一直糊人眼睛。
                var residue = alpha <= ResidueAlpha + 6;

                float ringW = residue
                    ? Math.Max(2.8f, size * 0.044f)
                    : Math.Max(3.5f, size * 0.055f);
                float dot = Math.Max(4f, size * 0.072f) * (residue ? 0.82f : 1f);

                // 深色画面用亮天蓝，浅色画面用深蓝：白底上亮蓝会糊成一片，黑底上深蓝又找不到。
                var onLight = LastBright;
                var main = onLight
                    ? Color.FromArgb(alpha, 3, 105, 161)
                    : Color.FromArgb(alpha, 56, 189, 248);
                var contrast = onLight
                    ? Color.FromArgb((int)(alpha * 0.92), 255, 255, 255)
                    : Color.FromArgb((int)(alpha * 0.55), 6, 12, 24);

                // 1) 柔光：径向渐变，越往外越透明——没有硬边，看着才像"光"不像"贴纸"
                if (!residue)
                {
                    var haloRect = new RectangleF(center - size * 0.5f, center - size * 0.5f, size, size);
                    using var path = new GraphicsPath();
                    path.AddEllipse(haloRect);
                    using var halo = new PathGradientBrush(path)
                    {
                        // 浅色底上柔光稍微重一点就是一圈灰雾，看着脏；浅色底只留一丝呼吸感
                        CenterColor = Color.FromArgb((int)(alpha * (onLight ? 0.07 : 0.30)), main.R, main.G, main.B),
                        SurroundColors = new[] { Color.FromArgb(0, main.R, main.G, main.B) },
                    };
                    g.FillPath(halo, path);
                }

                // 2) 环内一层薄雾：环和中心点不至于中间空一块，整体像一颗玻璃珠子
                if (!residue)
                {
                    using var mist = new SolidBrush(Color.FromArgb((int)(alpha * 0.14), main.R, main.G, main.B));
                    g.FillEllipse(mist, center - radius, center - radius, radius * 2, radius * 2);
                }

                // 3) 对比描边：先画一圈"垫底"的深/浅色，环压在上面，任何壁纸上都不糊
                var padW = ringW + (residue ? Math.Max(1.4f, size * 0.014f) : Math.Max(2.5f, size * 0.024f));
                using (var pad = new Pen(contrast, padW))
                {
                    g.DrawEllipse(pad, center - radius, center - radius, radius * 2, radius * 2);
                }

                // 4) 主环：圆头笔画，细一点更现代
                using (var ring = new Pen(main, ringW) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawEllipse(ring, center - radius, center - radius, radius * 2, radius * 2);
                }

                // 5) 中心点：实心圆 +（只在暗底上）一个白色高光芯，就是"鼠标停在这儿"
                //    白底上不能画白芯，否则中心会变成一个白洞，看着像环破了个口
                using (var dotEdge = new SolidBrush(contrast))
                {
                    g.FillEllipse(dotEdge, center - dot - 1.8f, center - dot - 1.8f, (dot + 1.8f) * 2, (dot + 1.8f) * 2);
                }
                using (var dotBrush = new SolidBrush(main))
                {
                    g.FillEllipse(dotBrush, center - dot, center - dot, dot * 2, dot * 2);
                }
                if (!onLight)
                {
                    var core = dot * 0.40f;
                    using var coreBrush = new SolidBrush(Color.FromArgb((int)(alpha * 0.92), 255, 255, 255));
                    g.FillEllipse(coreBrush, center - core, center - core, core * 2, core * 2);
                }

                // 6) 点击时的扩散波纹：一圈往外走、越走越淡
                if (Pulse > 1.02f)
                {
                    var waveR = radius * (0.62f + (Pulse - 1f) * 2.2f);
                    var waveAlpha = (int)Math.Clamp(alpha * (Pulse - 1f) * 2.6f, 0, alpha);
                    using var wave = new Pen(Color.FromArgb(waveAlpha, main.R, main.G, main.B), Math.Max(1.5f, size * 0.014f));
                    g.DrawEllipse(wave, center - waveR, center - waveR, waveR * 2, waveR * 2);
                }
            }

            UpdateLayered(handle, bitmap, LastX, LastY, size);
        }

        /// <summary>看一眼圈底下是深还是浅，好选配色。</summary>
        private static bool SampleBright(int x, int y, int size)
        {
            try
            {
                var r = Math.Max(10, size / 3);
                using var probe = new Bitmap(r * 2, r * 2);
                using (var g = Graphics.FromImage(probe))
                {
                    g.CopyFromScreen(x - r, y - r, 0, 0, new Size(r * 2, r * 2));
                }

                long sum = 0;
                var count = 0;
                for (var py = 0; py < probe.Height; py += 2)
                {
                    for (var px = 0; px < probe.Width; px += 2)
                    {
                        var pixel = probe.GetPixel(px, py);
                        sum += (pixel.R * 299 + pixel.G * 587 + pixel.B * 114) / 1000;
                        count++;
                    }
                }

                return count > 0 && sum / count >= 128;
            }
            catch
            {
                return false;
            }
        }

        private static void UpdateLayered(IntPtr handle, Bitmap bitmap, int x, int y, int size)
        {
            var screenDc = GetDC(IntPtr.Zero);
            var memDc = CreateCompatibleDC(screenDc);
            var hBitmap = IntPtr.Zero;
            var oldBitmap = IntPtr.Zero;
            try
            {
                hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);

                var dest = new Point32 { X = x - size / 2, Y = y - size / 2 };
                var src = new Point32 { X = 0, Y = 0 };
                var area = new Size32 { Width = size, Height = size };
                var blend = new Blend32
                {
                    BlendOp = 0,          // AC_SRC_OVER
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = 1,      // AC_SRC_ALPHA，位图自带 alpha
                };

                UpdateLayeredWindow(handle, screenDc, ref dest, ref area, memDc, ref src, 0, ref blend, 2);
                ShowWindow(handle, 4);    // SW_SHOWNOACTIVATE
            }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    SelectObject(memDc, oldBitmap);
                    DeleteObject(hBitmap);
                }

                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point32
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Size32
        {
            public int Width;
            public int Height;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Blend32
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr window);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr window, IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr obj);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateLayeredWindow(
            IntPtr window, IntPtr destDc, ref Point32 dest, ref Size32 size,
            IntPtr srcDc, ref Point32 src, uint colorKey, ref Blend32 blend, uint flags);
    }
}
