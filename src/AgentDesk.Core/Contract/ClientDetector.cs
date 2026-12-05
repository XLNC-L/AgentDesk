using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentDesk.Core.Contract;

/// <summary>
/// 猜"现在是谁在调用"。
/// <para>
/// 现在的 agent 工具太多，光靠人记着写 <c>--client</c> 迟早会漏，控制台顶部就会显示成
/// <c>agentdesk-cli</c> 这种没信息量的名字。这里按可信度从高到低猜三次：
/// 显式参数 → 环境变量指纹（Claude Code、Codex 这类都会给自己打标记）→ 父进程链的进程名。
/// 都猜不出来才退回 <c>agentdesk-cli</c>，让人一眼看出"这是没自报家门的调用"。
/// </para>
/// </summary>
public static class ClientDetector
{
    private const string Fallback = "agentdesk-cli";

    /// <summary>调用方明确选择不署名时用的名字。</summary>
    public const string AnonymousName = "匿名调用方";

    /// <summary>调用方身份：名字可能为 null（认不出来），<see cref="Source"/> 说明依据，便于排查。</summary>
    public sealed record Identity(string? Name, string Source);

    /// <summary>
    /// 把客户端在 MCP <c>initialize</c> 里自报的 <c>clientInfo.name</c> 规整成能看的名字。
    /// <para>
    /// 这是协议里规定的自报字段，比猜父进程链硬得多——MCP 服务端常是被 <c>node</c> / <c>npx</c>
    /// 拉起来的，往上猜两层经常什么也认不出，控制台就只剩「MCP 客户端」。
    /// </para>
    /// <para>
    /// 各家 id 写法不统一（<c>claude-code</c>、<c>cursor-vscode</c>、<c>trae-cn</c>…），
    /// 这里按包含关系归到同一个牌子；认不出的就照原样显示，不硬编一个名字糊过去。
    /// </para>
    /// </summary>
    public static string Normalize(string raw)
    {
        var name = raw.Trim();
        if (name.Length == 0)
        {
            return name;
        }

        var key = name.ToLowerInvariant();
        foreach (var (needle, tool) in SelfReportedAliases)
        {
            if (key.Contains(needle, StringComparison.Ordinal))
            {
                return tool;
            }
        }

        return name.Length > 40 ? name[..40] : name;
    }

    /// <summary>自报名字里的品牌关键词 → 控制台上显示的名字。</summary>
    private static readonly (string Needle, string Tool)[] SelfReportedAliases =
    {
        ("claude", "Claude Code"),
        ("codex", "Codex"),
        ("cursor", "Cursor"),
        ("trae", "Trae"),
        ("qoder", "Qoder"),
        ("windsurf", "Windsurf"),
        ("cline", "Cline"),
        ("codebuddy", "CodeBuddy"),
        ("kiro", "Kiro"),
        ("aider", "Aider"),
        ("gemini", "Gemini CLI"),
        ("opencode", "OpenCode"),
        ("qwen", "Qwen Code"),
        ("deepseek", "DeepSeek"),
        ("copilot", "GitHub Copilot"),
        ("antigravity", "Antigravity"),
        ("iflow", "iFlow"),
        ("doubao", "豆包"),
        ("豆包", "豆包"),
    };

    /// <summary>环境变量指纹：键名 → 工具名。这些变量是各家 CLI 自己往子进程里传的。</summary>
    private static readonly (string Prefix, string Name)[] EnvironmentMarks =
    {
        ("CLAUDECODE", "Claude Code"),
        ("CLAUDE_CODE_", "Claude Code"),
        ("ANTHROPIC_CLAUDE", "Claude Code"),
        ("CODEX_", "Codex"),
        ("OPENAI_CODEX", "Codex"),
        ("CURSOR_", "Cursor"),
        ("CLINE_", "Cline"),
        ("WINDSURF_", "Windsurf"),
        ("TRAE_", "Trae"),
        ("CODEBUDDY_", "CodeBuddy"),
        ("AIDER_", "Aider"),
        ("GEMINI_CLI", "Gemini CLI"),
        ("OPENCODE", "OpenCode"),
        ("KIRO_", "Kiro"),
        ("DEEPSEEK_", "DeepSeek"),
        ("CODEX_CLI", "Codex"),
        ("QWEN_CODE", "Qwen Code"),
        ("IFLOW_", "iFlow"),
    };

    /// <summary>进程名 → 工具名。只放"这就是一个 agent 宿主"的进程，终端和解释器要跳过继续往上找。</summary>
    private static readonly Dictionary<string, string> ProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = "Claude Code",
        ["codex"] = "Codex",
        ["cursor"] = "Cursor",
        ["windsurf"] = "Windsurf",
        ["trae"] = "Trae",
        ["trae cn"] = "Trae",
        ["trae-cn"] = "Trae",
        ["traecn"] = "Trae",
        ["trae cli"] = "Trae",
        ["qoder"] = "Qoder",
        ["antigravity"] = "Antigravity",
        ["codebuddy"] = "CodeBuddy",
        ["cline"] = "Cline",
        ["kiro"] = "Kiro",
        ["aider"] = "Aider",
        ["gemini"] = "Gemini CLI",
        ["opencode"] = "OpenCode",
        ["copilot"] = "GitHub Copilot",
        ["deepseek"] = "DeepSeek",
        ["deepseek-cli"] = "DeepSeek",
        ["deepseek cli"] = "DeepSeek",
        ["qwen"] = "Qwen Code",
    };

    /// <summary>
    /// 进程名前缀 → 工具名。同一个宿主常有好几个进程（Trae / Trae CN / TraeHelper），
    /// 精确表盖不住，就按品牌前缀认。
    /// </summary>
    private static readonly (string Prefix, string Name)[] ProcessPrefixes =
    {
        ("trae", "Trae"),
        ("cursor", "Cursor"),
        ("claude", "Claude Code"),
        ("codex", "Codex"),
        ("windsurf", "Windsurf"),
        ("qoder", "Qoder"),
        ("antigravity", "Antigravity"),
        ("codebuddy", "CodeBuddy"),
        ("deepseek", "DeepSeek"),
    };

    /// <summary>只是承载 agent 的壳子，名字没意义，继续往上找父进程。</summary>
    private static readonly HashSet<string> PassThrough = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "nodejs", "bun", "deno", "python", "python3", "pythonw", "py",
        "pwsh", "powershell", "cmd", "conhost", "windowsterminal", "wt",
        "wsl", "bash", "sh", "zsh",
        "code", "code-insiders", "devenv",
    };

    /// <summary>
    /// 认出调用方，并说明是怎么认出来的。
    /// <para>
    /// <see cref="Identity.Name"/> 为 null 表示"认不出来"——命令行要拿这个当拒绝的理由，
    /// 而不是随手编一个名字糊过去。
    /// </para>
    /// </summary>
    public static Identity Identify(string? explicitName)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            return new Identity(explicitName.Trim(), "命令行 --client");
        }

        // 自动识别的证据更硬（环境变量指纹、父进程链），排在 AGENTDESK_CLIENT 前面：
        // 之前那个环境变量优先级最高，导致"上一次为了测试写死的名字"会盖住这次真正的调用方——
        // 明明是 DeepSeek 在用，控制台却一直显示「验证Agent」。
        var declared = Environment.GetEnvironmentVariable("AGENTDESK_CLIENT")?.Trim();
        var ignored = string.IsNullOrWhiteSpace(declared)
            ? string.Empty
            : $"；没采用环境变量 AGENTDESK_CLIENT=「{declared}」，它只是兜底名";

        var fingerprinted = FromEnvironment();
        if (fingerprinted is not null)
        {
            return new Identity(fingerprinted, "环境变量指纹" + ignored);
        }

        var (process, depth) = FromProcessTree();
        if (process is not null)
        {
            return new Identity(process, $"父进程链第 {depth} 层" + ignored);
        }

        return string.IsNullOrWhiteSpace(declared)
            ? new Identity(null, "认不出来")
            : new Identity(declared, "环境变量 AGENTDESK_CLIENT（没有别的线索，按默认名）");
    }

    private static string? FromEnvironment()
    {
        var names = Environment.GetEnvironmentVariables().Keys.Cast<string>();
        foreach (var name in names)
        {
            foreach (var (prefix, tool) in EnvironmentMarks)
            {
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return tool;
                }
            }
        }

        return null;
    }

    private static (string? Name, int Depth) FromProcessTree()
    {
        try
        {
            var pid = Environment.ProcessId;
            for (var depth = 1; depth <= 6; depth++)
            {
                var parent = ParentOf(pid);
                if (parent <= 4)
                {
                    return (null, depth);
                }

                var name = NameOf(parent);
                if (name is null)
                {
                    return (null, depth);
                }

                if (ProcessNames.TryGetValue(name, out var tool))
                {
                    return (tool, depth);
                }

                foreach (var (prefix, prefixTool) in ProcessPrefixes)
                {
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return (prefixTool, depth);
                    }
                }

                if (!PassThrough.Contains(name))
                {
                    // 撞上一个既不认识也不是壳子的进程，就别再往上猜了（多半猜到 explorer 上）。
                    return (null, depth);
                }

                pid = parent;
            }
        }
        catch (Exception)
        {
            // 拿不到父进程只是少了个名字，不该让命令失败。
        }

        return (null, 0);
    }

    private static string? NameOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>父进程 PID。.NET 没给现成 API，问一次 ntdll。</summary>
    private static int ParentOf(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return 0;
        }

        try
        {
            var info = default(ProcessBasicInformation);
            var status = NtQueryInformationProcess(handle, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _);
            return status == 0 ? info.InheritedFromUniqueProcessId.ToInt32() : 0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const int ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr handle, int infoClass, ref ProcessBasicInformation info, int length, out int returned);
}

