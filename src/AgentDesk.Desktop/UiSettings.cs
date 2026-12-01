using System.IO;
using System.Text.Json;

namespace AgentDesk.Desktop;

/// <summary>
/// 界面设置，存在 <c>%LOCALAPPDATA%\AgentDesk\ui.json</c>。
/// 旧版 WinUI 控制台写过的 <c>badgeOn</c> 等字段要能读进来，所以属性名保持原样。
/// </summary>
public sealed class UiSettings
{
    /// <summary>system / dark / light。</summary>
    public string Theme { get; set; } = "system";

    /// <summary>工具条按钮上要不要显示图标（有人嫌图标粗糙就关掉）。</summary>
    public bool ShowIcons { get; set; } = true;

    public bool BadgeOn { get; set; } = true;

    public bool BadgeBottomLeft { get; set; }

    /// <summary>画面固定 16:9：窗口怎么缩放都不变形，比例不对时用背景留边。</summary>
    public bool LockAspect { get; set; } = true;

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

    public void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            App.Log("写入 ui.json 失败：" + ex.Message);
        }
    }

    public UiSettings Clone() => new()
    {
        Theme = Theme,
        ShowIcons = ShowIcons,
        BadgeOn = BadgeOn,
        BadgeBottomLeft = BadgeBottomLeft,
        LockAspect = LockAspect,
    };

    public void CopyFrom(UiSettings other)
    {
        Theme = other.Theme;
        ShowIcons = other.ShowIcons;
        BadgeOn = other.BadgeOn;
        BadgeBottomLeft = other.BadgeBottomLeft;
        LockAspect = other.LockAspect;
    }
}
