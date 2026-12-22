using System.IO;
using System.Text;

namespace AgentDesk.Desktop;

/// <summary>
/// 往第三方 agent 的规则文件（CLAUDE.md、.cursorrules、AGENTS.md 之类）里写一段受管内容，
/// 并且能按原样撤掉。
/// <para>
/// 核心原则：别人的文件不能当成自己的。只动两端标记之间的东西，标记外一个字都不碰；
/// 标记只有一半就报错不猜；编码、BOM、换行全部沿用原文件——否则 git 会把整个文件算成重写。
/// </para>
/// <para>
/// 标记用 HTML 注释：.md / .mdc / .cursorrules / .txt 都能容得下，渲染出来也看不见。
/// </para>
/// </summary>
internal static class RuleWriter
{
    /// <summary>开头标记。后面那半句是给人看的：有人手删标记之后还能知道这是谁写的。</summary>
    private const string BeginMark = "<!-- agentdesk:begin 这段由 AgentDesk 维护，删掉标记会让它下次重写一遍 -->";

    private const string EndMark = "<!-- agentdesk:end -->";

    /// <summary>要写进去的正文。保持短：规则文件是每轮都进上下文的，写成手册反而没人读。</summary>
    public static string Body { get; } = string.Join("\n", new[]
    {
        "## 操作这台电脑（AgentDesk）",
        "",
        "这台机器上有一个独立的桌面分身。凡是要在桌面上点、打、看画面的操作，一律走 AgentDesk，",
        "不要用 pyautogui / win32api / 截图库自己来——那些会打在我正在用的前台桌面上。",
        "",
        "- 命令行：`agentdesk-cli.exe`；MCP：工具名以 `agentdesk_` 开头；",
        "  HTTP：地址和令牌在 `%LOCALAPPDATA%\\AgentDesk\\http.endpoint`",
        "- 第一次调用先 `whoami` 署名，否则点击、输入、启动程序会被拒",
        "- 动手前先 `ensure --timeout 40`，再 `status`；看到「人在操作」就停手",
        "- 坐标是分身桌面的像素；截图默认缩到 1280，图上的点要乘回缩放比才是真坐标",
        "- 点按钮优先 `uia-click --name \"保存\"`，拿不到控件才退回 `click --x/--y`",
        "- 点完加 `--verify` 确认生效；等界面用 `wait`，不要 `sleep`",
        "- 任务完成后保存结果，确认无人接管、没有其他人使用或未完成作业，主动用 `agentdesk_logoff {allowDangerous:true}` 或 `logoff --allow-dangerous` 注销本次唤起的分身。用户要求保留时除外。",
        "- 注销会话、退出后台服务、往系统目录写、执行脚本默认被拒，确实要做加 `--allow-dangerous`",
    });

    /// <summary>文件里已经有完整的受管段落。</summary>
    public static bool HasBlock(string path)
    {
        try
        {
            var text = Read(path).Text;
            var beginAt = text.IndexOf(BeginMark, StringComparison.Ordinal);
            var endAt = text.IndexOf(EndMark, StringComparison.Ordinal);
            return beginAt >= 0 && endAt > beginAt;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>写入或更新受管段落。没有标记就追加到末尾。</summary>
    public static bool TryApply(string path, out string message)
    {
        try
        {
            if (!File.Exists(path))
            {
                message = "文件不存在：" + path;
                return false;
            }

            var file = Read(path);
            var text = file.Text;
            var newline = file.Newline;
            var block = BeginMark + newline + Body.Replace("\n", newline) + newline + EndMark;

            var beginAt = text.IndexOf(BeginMark, StringComparison.Ordinal);
            var endAt = text.IndexOf(EndMark, StringComparison.Ordinal);

            // 只有一半标记：多半是人手改坏了，这时候补全和删除都可能毁掉他自己的内容。
            if (beginAt >= 0 != endAt >= 0)
            {
                message = "文件里只有一半标记（有开头没结尾，或反过来），没敢动。先手工删掉那半截再试。";
                return false;
            }

            if (beginAt >= 0 && endAt < beginAt)
            {
                message = "标记顺序反了（结尾在开头前面），没敢动。先手工修一下。";
                return false;
            }

            string updated;
            if (beginAt >= 0)
            {
                updated = text[..beginAt] + block + text[(endAt + EndMark.Length)..];
            }
            else
            {
                // 追加到末尾：上一段和这段之间留一个空行，别贴在一起。
                var trimmed = text.TrimEnd('\r', '\n');
                var gap = trimmed.Length == 0 ? string.Empty : newline + newline;
                updated = trimmed + gap + block + newline;
            }

            if (string.Equals(updated, text, StringComparison.Ordinal))
            {
                message = "内容没变化";
                return true;
            }

            Write(path, updated, file);
            message = beginAt >= 0 ? "已更新文件里的 AgentDesk 段落" : "已追加到文件末尾";
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            message = "没有写权限（文件只读，或在受保护目录里）";
            return false;
        }
        catch (IOException ex)
        {
            message = "文件被占用或写入失败：" + ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            message = "写入失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>把受管段落整个撤掉，恢复成没有 AgentDesk 的样子。</summary>
    public static bool TryRevert(string path, out string message)
    {
        try
        {
            if (!File.Exists(path))
            {
                message = "文件已经不在了，跳过";
                return true;
            }

            var file = Read(path);
            var text = file.Text;
            var beginAt = text.IndexOf(BeginMark, StringComparison.Ordinal);
            var endAt = text.IndexOf(EndMark, StringComparison.Ordinal);

            if (beginAt < 0 && endAt < 0)
            {
                message = "文件里没有 AgentDesk 段落，不用还原";
                return true;
            }

            if (beginAt < 0 || endAt < beginAt)
            {
                message = "标记不完整，没敢动。请手工删掉 AgentDesk 那一段。";
                return false;
            }

            var updated = Tidy(text[..beginAt] + text[(endAt + EndMark.Length)..], file.Newline);
            Write(path, updated, file);
            message = "已把 AgentDesk 段落撤掉";
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            message = "没有写权限（文件只读，或在受保护目录里）";
            return false;
        }
        catch (IOException ex)
        {
            message = "文件被占用或写入失败：" + ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            message = "还原失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 撤掉之后收拾空行：原来段落的上下各留了一个空行，删掉段落会剩一串空行。
    /// 连续超过两个空行压成两个，末尾不留空行。
    /// </summary>
    private static string Tidy(string text, string newline)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>(lines.Length);
        var blanks = 0;

        foreach (var line in lines)
        {
            if (line.Trim().Length == 0)
            {
                blanks++;
                if (blanks > 2)
                {
                    continue;
                }
            }
            else
            {
                blanks = 0;
            }

            kept.Add(line);
        }

        while (kept.Count > 0 && kept[^1].Trim().Length == 0)
        {
            kept.RemoveAt(kept.Count - 1);
        }

        return kept.Count == 0 ? string.Empty : string.Join(newline, kept) + newline;
    }

    private sealed record FileContent(string Text, Encoding Encoding, string Newline);

    /// <summary>
    /// 读文件并记住它的编码和换行。写回时按原样来：混着写会让 git 把整个文件算成改动，
    /// 用户一看 diff 就再也不敢点这个按钮了。
    /// </summary>
    private static FileContent Read(string path)
    {
        var bytes = File.ReadAllBytes(path);

        string text;
        Encoding encoding;

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            text = new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
            encoding = new UTF8Encoding(true);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            encoding = new UnicodeEncoding(false, true);
        }
        else
        {
            text = new UTF8Encoding(false).GetString(bytes);
            encoding = new UTF8Encoding(false);
        }

        // 换行按第一个换行符判定：混着 CRLF 和 LF 的文件（手改过、或工具追加过）也照原样留着，
        // 否则一写回就把整份文件统一成一种换行，git 上看起来像整篇重写。
        var firstLf = text.IndexOf('\n');
        var newline = firstLf > 0 && text[firstLf - 1] == '\r' ? "\r\n" : "\n";
        return new FileContent(text, encoding, newline);
    }

    /// <summary>先写临时文件再整体替换：写到一半崩掉也不会把原文件留成半截。</summary>
    private static void Write(string path, string text, FileContent file)
    {
        // 原样写，不做换行归一化：新增的段落已经按 file.Newline 拼好，
        // 这里再统一整份文件的换行就会动到别人的内容。
        var tmp = path + ".agentdesk-tmp";

        File.WriteAllText(tmp, text, file.Encoding);

        try
        {
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 替换失败别留下垃圾文件。
            try { File.Delete(tmp); } catch { /* 删不掉就算了 */ }
            throw;
        }
    }
}