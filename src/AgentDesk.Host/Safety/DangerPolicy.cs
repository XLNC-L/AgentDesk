using System.IO;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Host.Safety;

/// <summary>
/// 危险动作准入。分三档：
/// <list type="bullet">
/// <item>放行：看一眼、点一下、打字、抓图 —— agent 的日常。</item>
/// <item>记账：会改文件或起程序，但本身是正常工作，写进审计就行。</item>
/// <item>拦下：会把人的会话掀掉、往系统目录写东西、或执行脚本。要显式带
/// <c>--allow-dangerous</c> 才放行。</item>
/// </list>
/// </summary>
internal static class DangerPolicy
{
    /// <summary>不需要审计的高频命令：它们不改变状态，每秒几十条。</summary>
    public static bool IsNoise(string command) =>
        command is Commands.AgentMove or Commands.AgentWheel;

    /// <summary>查询类，不进审计也不进"最近动作"。</summary>
    public static bool IsQuery(string command) =>
        command is Commands.Status or Commands.AgentStatus or Commands.AgentWindows
            or Commands.AgentUia or Commands.AgentWaitUia or Commands.Environment or Commands.EnvironmentPlan
            or Commands.EnvironmentCheck or Commands.Audit or Commands.AgentPs
            or Commands.AgentJobList or Commands.AgentJobOutput;

    /// <summary>返回拦下的理由；<c>null</c> 表示放行。</summary>
    public static string? Refuse(string command, JsonElement arguments, bool allowDangerous)
    {
        var reason = Why(command, arguments);
        return reason is null || allowDangerous ? null : reason;
    }

    private static string? Why(string command, JsonElement arguments)
    {
        switch (command)
        {
            case Commands.Logoff:
                return "注销会把子会话立刻关掉：里面所有窗口、没保存的文件、agent 手上的上下文全没了。";

            case Commands.Shutdown:
                return "这会让后台服务退出（连带注销会话），控制台那边也会掉线。";

            case Commands.PushFile:
            {
                var to = OptionalString(arguments, "to");
                if (string.IsNullOrWhiteSpace(to))
                {
                    return null;
                }

                var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(to));
                return IsSystemLocation(full)
                    ? $"目标是系统目录（{full}），往这里放文件可能影响整个系统。"
                    : null;
            }

            case Commands.PullFile:
            {
                // 取回本身是读，但"写到哪里"一样可能踩系统目录。
                var to = OptionalString(arguments, "to");
                if (string.IsNullOrWhiteSpace(to))
                {
                    return null;
                }

                var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(to));
                return IsSystemLocation(full)
                    ? $"目标写在系统目录（{full}），换个地方放更安全。"
                    : null;
            }

            case Commands.AgentShell:
            {
                var path = OptionalString(arguments, "path") ?? string.Empty;
                var extension = Path.GetExtension(path).ToLowerInvariant();
                return extension is ".ps1" or ".bat" or ".cmd" or ".vbs" or ".js" or ".hta" or ".msi" or ".reg"
                    ? $"要执行的是脚本/安装包（{extension}），它在子会话里能做的事不受参数约束。"
                    : null;
            }

            default:
                return null;
        }
    }

    private static bool IsSystemLocation(string path)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }

            if (path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? OptionalString(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
