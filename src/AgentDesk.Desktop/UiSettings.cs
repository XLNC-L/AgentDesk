using System.IO;
using System.Text.Json;
using AgentDesk.Core;

namespace AgentDesk.Desktop;

/// <summary>
/// 界面设置，存在 <c>%LOCALAPPDATA%\AgentDesk\ui.json</c>。
/// 旧版 WinUI 控制台写过的 <c>badgeOn</c> 等字段要能读进来，所以属性名保持原样。
/// </summary>
public sealed class UiSettings
{
    /// <summary>system / dark / light。</summary>
    public string Theme { get; set; } = "system";

    /// <summary>
    /// 子会话的登录密码，DPAPI 加密后的 base64（见 <see cref="Secret"/>）。
    /// 存着它，画面重连时就能自动登录，不用每次手输；留空就还是弹凭据框。
    /// </summary>
    public string SessionPasswordCipher { get; set; } = string.Empty;

    /// <summary>明文密码的读写口，落盘走加密字段。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SessionPassword
    {
        get => Secret.Unprotect(SessionPasswordCipher);
        set => SessionPasswordCipher = Secret.Protect(value);
    }

    /// <summary>工具条按钮上要不要显示图标（有人嫌图标粗糙就关掉）。</summary>
    public bool ShowIcons { get; set; } = true;

    /// <summary>只显示图标、不显示文字。关掉「显示图标」时这一项没有意义。</summary>
    public bool IconOnly { get; set; }

    /// <summary>
    /// 人在画面上动手就自动接管。关掉之后只剩顶栏「接管」按钮、CLI 与 MCP 的手动 takeover；
    /// 用别的输入工具（手写板、宏键盘）误触发时关它。
    /// </summary>
    public bool AutoTakeover { get; set; } = true;

    /// <summary>自动接管后停手多少秒自动交回。落盘值可能被手改坏，用 <see cref="AutoReleaseSecondsEffective"/> 取。</summary>
    public int AutoReleaseSeconds { get; set; } = 25;

    /// <summary>5~600 秒。太小会让 agent 刚接手就被交回，太大人以为坏了。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int AutoReleaseSecondsEffective => Math.Clamp(AutoReleaseSeconds, 5, 600);

    public bool BadgeOn { get; set; } = true;

    /// <summary>
    /// 「抓一帧」存下来之后要不要顺手打开它所在目录并选中文件。默认开（原来的行为）；
    /// 连着抓几十张时关掉，免得资源管理器窗口一直往脸上弹。
    /// </summary>
    public bool OpenShotFolder { get; set; } = true;

    /// <summary>画面固定 16:9：窗口怎么缩放都不变形，比例不对时用背景留边。</summary>
    public bool LockAspect { get; set; } = true;

    /// <summary>
    /// 固定比例时是否铺满可用区域：开着就按 16:9 等比放大到盖住整块区域，多出来的边裁掉；
    /// 关着就用最大内接矩形，四周留边看完整画面。
    /// </summary>
    public bool FillScreen { get; set; }

    /// <summary>
    /// 画面对应的会话分辨率：auto 表示跟着窗口走；其余是 宽x高（如 1920x1080）。
    /// 选固定档位后会话分辨率不再随窗口变，画面由 RDP 自己缩放到控件里。
    /// </summary>
    public string DesktopSize { get; set; } = "auto";

    /// <summary>
    /// 画面自适应缩放：开着的时候会话分辨率钉死不动，窗口放大缩小由 RDP 客户端把整幅画面
    /// 缩放进控件（SmartSizing + EnableZoom），拖动窗口即时跟手、不重排桌面。
    /// 关掉就是 1:1 模式：画面像素和窗口像素对齐，清晰，但改尺寸要重设会话分辨率。
    /// </summary>
    public bool AdaptiveScale { get; set; } = true;

    /// <summary>
    /// 关窗口时怎么办：tray 收进右下角托盘让 agent 继续跑（默认）、ask 每次问一句、exit 直接退出不问。
    /// 默认收托盘是因为这套东西的价值就在后台常驻——顺手点个 × 把后台带走，agent 就再也接不上了。
    /// </summary>
    public string CloseAction { get; set; } = "tray";

    // ── 省内存：默认关。目前只有一条真有用的：托盘待久了把画面控件释放掉。──

    /// <summary>收进托盘超过 60 秒就把画面控件整个释放掉，恢复时重新连。实测省 100 多兆，代价是回来要等一下。</summary>
    public bool ReleaseSurfaceOnTray { get; set; }

    public bool AutoPictureInPicture { get; set; } = true;

    /// <summary>
    /// 永久管理员权限：建一个登录触发的计划任务，以后每次开机都以管理员身份启动，
    /// 不再每次弹 UAC。默认关。关掉会把任务删掉。
    /// </summary>
    public bool AlwaysAdmin { get; set; }

    /// <summary>
    /// 登录时自动在后台启动：建一个登录触发的计划任务，把控制台以「后台常驻」形态拉起来
    /// （窗口在屏幕外、托盘留图标、会话等 agent 第一条命令再建）。默认关。
    /// 关掉开关会删任务，并问一句要不要把正在跑的这个也关掉。
    /// </summary>
    public bool BackgroundOnLogon { get; set; }

    /// <summary>
    /// 已经接管的第三方规则文件（CLAUDE.md、.cursorrules、AGENTS.md 之类）。
    /// 只记路径：正文写在文件自己的受管段落里，这里不留副本，免得两边对不上。
    /// </summary>
    public List<string> RuleTargets { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "ui.json");

    public static UiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<UiSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("读取 ui.json 失败：" + ex.Message);
        }

        return new UiSettings();
    }

    public bool Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = FilePath + "." + Environment.ProcessId + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
                File.Move(temp, FilePath, overwrite: true);
            }
            finally { File.Delete(temp); }

            // 卸载器不解析 JSON，只认这份纯文本清单：每行一个规则文件路径。
            // 卸载时按它把写进别人文件里的 AgentDesk 段落撤掉，不留尾巴。
            if (!string.IsNullOrEmpty(directory))
            {
                try { File.WriteAllLines(Path.Combine(directory, "rules-targets.txt"), RuleTargets); }
                catch (Exception ex) { App.Log("写规则文件清单失败：" + ex.Message); }
            }
        }
        catch (Exception ex)
        {
            App.Log("写入 ui.json 失败：" + ex.Message);
            return false;
        }
        return true;
    }

    public UiSettings Clone() => new()
    {
        Theme = Theme,
        SessionPasswordCipher = SessionPasswordCipher,
        ShowIcons = ShowIcons,
        IconOnly = IconOnly,
        AutoTakeover = AutoTakeover,
        AutoReleaseSeconds = AutoReleaseSeconds,
        BadgeOn = BadgeOn,
        OpenShotFolder = OpenShotFolder,
        LockAspect = LockAspect,
        FillScreen = FillScreen,
        DesktopSize = DesktopSize,
        AdaptiveScale = AdaptiveScale,
        CloseAction = CloseAction,
        ReleaseSurfaceOnTray = ReleaseSurfaceOnTray,
        AutoPictureInPicture = AutoPictureInPicture,
        AlwaysAdmin = AlwaysAdmin,
        BackgroundOnLogon = BackgroundOnLogon,
        RuleTargets = new List<string>(RuleTargets),
    };

    public void CopyFrom(UiSettings other)
    {
        Theme = other.Theme;
        SessionPasswordCipher = other.SessionPasswordCipher;
        ShowIcons = other.ShowIcons;
        IconOnly = other.IconOnly;
        AutoTakeover = other.AutoTakeover;
        AutoReleaseSeconds = other.AutoReleaseSeconds;
        BadgeOn = other.BadgeOn;
        OpenShotFolder = other.OpenShotFolder;
        LockAspect = other.LockAspect;
        FillScreen = other.FillScreen;
        DesktopSize = other.DesktopSize;
        AdaptiveScale = other.AdaptiveScale;
        CloseAction = other.CloseAction;
        ReleaseSurfaceOnTray = other.ReleaseSurfaceOnTray;
        AutoPictureInPicture = other.AutoPictureInPicture;
        AlwaysAdmin = other.AlwaysAdmin;
        BackgroundOnLogon = other.BackgroundOnLogon;
        RuleTargets = new List<string>(other.RuleTargets);
    }
}


