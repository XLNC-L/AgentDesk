using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AgentDesk.Desktop;

/// <summary>
/// 右下角的托盘图标。主窗口收进来之后，这是唯一还能把它叫回来的把手。
/// <para>
/// 菜单用 WPF 的 <see cref="ContextMenu"/> 而不是 WinForms 的 ContextMenuStrip：
/// 后者是系统旧样式，右键一弹出来就和整套 Fluent 界面脱节。
/// </para>
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _icon;
    private readonly ContextMenu _menu;
    private readonly MenuItem _statusItem;
    private bool _disposed;

    /// <summary>双击图标：回到主界面（专注模式下就是退出专注）。</summary>
    public event Action? OpenRequested;

    /// <summary>菜单里点「专注模式」。</summary>
    public event Action? FocusRequested;

    /// <summary>菜单里点「退出」。</summary>
    public event Action? ExitRequested;

    public TrayIcon(Window owner)
    {
        _icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "AgentDesk",
            Visible = true,
        };

        // 单击就回来：Win11 的图标默认收在「显示隐藏的图标」面板里，
        // 那一下点击会先把面板收掉，双击的第二下落在别处，反而收不到。
        _icon.MouseClick += OnMouseClick;

        _statusItem = new MenuItem
        {
            Header = "空闲",
            IsEnabled = false,
            FontWeight = FontWeights.SemiBold,
        };

        _menu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            PlacementTarget = owner,
            StaysOpen = false,
        };

        // 和控制中心那套菜单一个底色，别在托盘上冒出一个纯白菜单。
        _menu.SetResourceReference(Control.ForegroundProperty, "AdTextPrimary");
        _menu.SetResourceReference(Control.BackgroundProperty, "AdCardBackground");

        _menu.Items.Add(Item("打开主界面", () => OpenRequested?.Invoke()));
        _menu.Items.Add(Item("专注模式（小窗）", () => FocusRequested?.Invoke()));
        _menu.Items.Add(new Separator());
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(Item("退出 AgentDesk", () => ExitRequested?.Invoke()));
    }

    private static object Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>主窗口收起来的时候给一句提示，只给一次。</summary>
    public void Balloon(string title, string text)
    {
        try
        {
            _icon.ShowBalloonTip(3000, title, text, System.Windows.Forms.ToolTipIcon.None);
        }
        catch
        {
            // 通知区域被系统关掉时这里会失败，不影响功能。
        }
    }

    /// <summary>托盘提示和菜单里的状态行跟着会话状态走。</summary>
    public void SetStatus(string line, string tip)
    {
        _statusItem.Header = line;

        // NotifyIcon.Text 有 63 字符上限，超了老版本直接抛异常。
        var text = "AgentDesk · " + tip;
        if (text.Length > 63)
        {
            text = text[..60] + "…";
        }

        try
        {
            _icon.Text = text;
        }
        catch
        {
            // 同上，纯粹是提示文字。
        }
    }

    private void OnMouseClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button == System.Windows.Forms.MouseButtons.Left)
        {
            OpenRequested?.Invoke();
            return;
        }

        if (e.Button != System.Windows.Forms.MouseButtons.Right)
        {
            return;
        }

        // 托盘右键这一下先被 NotifyIcon 吃掉，直接弹菜单会被它自己点掉。
        // 挪到下一个消息循环再开，菜单才稳。
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _menu.IsOpen = false;
            _menu.Placement = PlacementMode.MousePoint;
            _menu.IsOpen = true;
        });
    }

    private static Icon LoadIcon()
    {
        try
        {
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AgentDesk.ico"));
            if (stream is not null)
            {
                using var data = stream.Stream;
                // ico 里有多档尺寸，按当前 DPI 下的小图标尺寸挑最贴的那张。
                return new Icon(data, System.Windows.Forms.SystemInformation.SmallIconSize);
            }
        }
        catch
        {
            // 资源没了也要有个图标，退回系统默认。
        }

        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _menu.IsOpen = false;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
