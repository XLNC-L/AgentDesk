using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentDesk.Cli;

/// <summary>
/// 猜"现在是谁在调用"。
/// <para>
/// 现在的 agent 工具太多，光靠人记着写 <c>--client</c> 迟早会漏，控制台顶部就会显示成
/// <c>agentdesk-cli</c> 这种没信息量的名字。这里按可信度从高到低猜三次：
/// 显式参数 → 环境变量指纹（Claude Code、Codex 这类都会给自己打标记）→ 父进程链的进程名。
/// 都猜不出来才退回 <c>agentdesk-cli</c>，让人一眼看出"这是没自报家门的调用"。
/// </para>
/// </summary>
internal static class ClientDetector
{
    private const string Fallback = "agentdesk-cli";

    /// <summary>调用方明确选择不署名时用的名字。</summary>
    public const string AnonymousName = "匿名调用方";

    /// <summary>调用方身份：名字可能为 null（认不出来），<see cref="Source"/> 说明依据，便于排查。</summary>
    public sealed record Identity(string? Name, string Source);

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
    };

    /// <summary>进程名 → 工具名。只放"这就是一个 agent 宿主"的进程，终端和解释器要跳过继续往上找。</summary>
    private static readonly Dictionary<string, string> ProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = "Claude Code",
        ["codex"] = "Codex",
        ["cursor"] = "Cursor",
        ["windsurf"] = "Windsurf",
        ["trae"] = "Trae",
        ["qoder"] = "Qoder",
        ["antigravity"] = "Antigravity",
        ["codebuddy"] = "CodeBuddy",
        ["cline"] = "Cline",
        ["kiro"] = "Kiro",
        ["aider"] = "Aider",
        ["gemini"] = "Gemini CLI",
        ["opencode"] = "OpenCode",
        ["copilot"] = "GitHub Copilot",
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

        var declared = Environment.GetEnvironmentVariable("AGENTDESK_CLIENT");
        if (!string.IsNullOrWhiteSpace(declared))
        {
            return new Identity(declared.Trim(), "环境变量 AGENTDESK_CLIENT");
        }

        var fingerprinted = FromEnvironment();
        if (fingerprinted is not null)
        {
            return new Identity(fingerprinted, "环境变量指纹");
        }

        var (process, depth) = FromProcessTree();
        return process is not null
            ? new Identity(process, $"父进程链第 {depth} 层")
            : new Identity(null, "认不出来");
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
