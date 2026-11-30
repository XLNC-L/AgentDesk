using System.Diagnostics;
using System.Text.Json;

namespace AgentDesk.Agent;

/// <summary>
/// 跑在子会话内的 agent daemon。
/// <para>
/// P0 只做两件事：自报会话号、写心跳文件（主端据此判断 agent 是否活着）。
/// P1 在这里接入：WGC 采集、SendInput 注入、UIA 树导出、与 Host 的帧流通道。
/// </para>
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var sessionId = Process.GetCurrentProcess().SessionId;
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "agent");
        Directory.CreateDirectory(directory);

        var heartbeatPath = Path.Combine(directory, $"agent-{Environment.ProcessId}.json");

        Console.WriteLine($"AgentDesk.Agent pid={Environment.ProcessId} session={sessionId}");
        Console.WriteLine($"heartbeat -> {heartbeatPath}");

        while (true)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    pid = Environment.ProcessId,
                    session = sessionId,
                    at = DateTime.Now.ToString("O"),
                    capabilities = new[] { "heartbeat" },
                });
                File.WriteAllText(heartbeatPath, payload);
            }
            catch (Exception ex)
            {
                Console.WriteLine("写心跳失败：" + ex.Message);
            }

            // TODO(P1): 采集帧（Windows.Graphics.Capture / DXGI Desktop Duplication）
            // TODO(P1): 注入输入（SendInput，含 Ctrl/Alt/Win 组合键）
            // TODO(P1): 导出 UIA 树（窗口枚举 + AutomationElement 树）
            // TODO(P1): 与 Host 建立帧流与命令通道

            Thread.Sleep(2000);
        }
    }
}
