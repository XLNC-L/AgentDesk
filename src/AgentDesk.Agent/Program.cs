using System.IO;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentDesk.Core.Contract;

namespace AgentDesk.Agent;

/// <summary>
/// 跑在子会话内的 agent daemon。
/// <para>
/// 反向连接 Host 的 Agent 通道（子会话与主会话共享回环网络），
/// 之后由 Host 转发"抓屏 / 点击 / 输入"指令。心跳文件用于故障排查。
/// </para>
/// </summary>
internal static class Program
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static int Main()
    {
        var sessionId = Process.GetCurrentProcess().SessionId;
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDesk", "agent");
        Directory.CreateDirectory(directory);
        var heartbeatPath = Path.Combine(directory, $"agent-{Environment.ProcessId}.json");

        Console.WriteLine($"AgentDesk.Agent pid={Environment.ProcessId} session={sessionId}");

        // 子会话里是一张"给人看"的桌面，Agent 的黑色控制台窗口很碍事，起来之后就摘掉。
        ConsoleFlush();

        var heartbeat = new Thread(() => Heartbeat(heartbeatPath, sessionId));
        heartbeat.IsBackground = true;
        heartbeat.Start();

        var endpoint = WaitEndpoint(TimeSpan.FromSeconds(90));
        if (endpoint is null)
        {
            Console.WriteLine("没有等到 Host 的 agent 通道端点文件，退出。");
            return 2;
        }

        return RunLoop(endpoint, sessionId);
    }

    private static void ConsoleFlush()
    {
        try
        {
            FreeConsole();
            Console.SetOut(System.IO.StreamWriter.Null);
        }
        catch (Exception)
        {
            // 摘不掉就留着，不影响功能。
        }
    }

    private static IpcEndpoint? WaitEndpoint(TimeSpan timeout)
    {
        var deadline = DateTime.Now + timeout;
        while (DateTime.Now < deadline)
        {
            var endpoint = AgentEndpointStore.Load();
            if (endpoint is not null)
            {
                return endpoint;
            }

            Thread.Sleep(500);
        }

        return null;
    }

    private static int RunLoop(IpcEndpoint endpoint, int sessionId)
    {
        var deadline = DateTime.Now + TimeSpan.FromSeconds(30);
        while (DateTime.Now < deadline)
        {
            try
            {
                var client = new TcpClient();
                client.Connect("127.0.0.1", endpoint.Port);
                return Serve(client, endpoint, sessionId);
            }
            catch (Exception ex)
            {
                Console.WriteLine("连接 Host 失败，重试：" + ex.Message);
                Thread.Sleep(1000);
            }
        }

        return 3;
    }

    private static int Serve(TcpClient client, IpcEndpoint endpoint, int sessionId)
    {
        using (client)
        {
            var stream = client.GetStream();
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            var reader = new StreamReader(stream, new UTF8Encoding(false));

            writer.WriteLine(JsonSerializer.Serialize(new
            {
                token = endpoint.Token,
                command = AgentCommands.Hello,
                arguments = new { pid = Environment.ProcessId, session = sessionId },
            }, Json));

            Console.WriteLine("已连上 Host agent 通道");

            while (true)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    Console.WriteLine("Host 断开");
                    return 0;
                }

                string reply;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var command = document.RootElement.GetProperty("command").GetString() ?? string.Empty;
                    var arguments = document.RootElement.TryGetProperty("arguments", out var args) ? args : default;

                    if (command == AgentCommands.Ping)
                    {
                        reply = JsonSerializer.Serialize(new { ok = true, message = "pong" }, Json);
                    }
                    else if (command == AgentCommands.Capture)
                    {
                        // 抓图要连尺寸一起回去：图是缩过的，坐标是桌面的，
                        // 调用方（CLI / MCP / HTTP）不拿到这两个数就只能猜，一猜就点偏。
                        var (ok, message, shot) = AgentOps.CaptureShot(arguments);
                        reply = JsonSerializer.Serialize(
                            new
                            {
                                ok,
                                message,
                                data = new
                                {
                                    path = shot.Path,
                                    width = shot.Width,
                                    height = shot.Height,
                                    desktopWidth = shot.DesktopWidth,
                                    desktopHeight = shot.DesktopHeight,
                                    scale = Math.Round(shot.Scale, 4),
                                    brightness = Math.Round(shot.Brightness, 1),
                                },
                            },
                            Json);
                    }
                    else if (command == AgentCommands.Windows)
                    {
                        reply = JsonSerializer.Serialize(new { ok = true, data = AgentOps.ListWindows() }, Json);
                    }
                    else if (command == AgentCommands.Uia)
                    {
                        var depth = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("depth", out var d)
                            ? d.GetInt32()
                            : 5;
                        var max = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("max", out var m)
                            ? m.GetInt32()
                            : 200;
                        var window = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("window", out var w)
                                     && w.ValueKind == JsonValueKind.String
                            ? w.GetString()
                            : null;
                        reply = JsonSerializer.Serialize(
                            new { ok = true, data = AgentOps.DumpUia(depth, max, window) }, Json);
                    }
                    else
                    {
                        var (ok, message) = AgentOps.Execute(command, arguments);
                        reply = JsonSerializer.Serialize(new { ok, message }, Json);
                    }
                }
                catch (Exception ex)
                {
                    LogFailure(ex);
                    // 参数/状态类的异常，消息本身就是给调用方看的说明，别糊一个类名上去。
                    var text = ex is ArgumentException or InvalidOperationException
                        ? ex.Message
                        : ex.GetType().Name + ": " + ex.Message;
                    reply = JsonSerializer.Serialize(new { ok = false, message = text }, Json);
                }

                writer.WriteLine(reply);
            }
        }
    }

    private static void LogFailure(Exception ex)
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentDesk", "agent", $"agent-{Environment.ProcessId}.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {ex}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 日志写不进去也继续服务。
        }
    }

    private static void Heartbeat(string path, int sessionId)
    {
        while (true)
        {
            try
            {
                File.WriteAllText(path, JsonSerializer.Serialize(new
                {
                    pid = Environment.ProcessId,
                    session = sessionId,
                    at = DateTime.Now.ToString("O"),
                    capabilities = new[] { "capture", "input", "windows", "heartbeat" },
                }, Json));
            }
            catch (Exception ex)
            {
                Console.WriteLine("写心跳失败：" + ex.Message);
            }

            Thread.Sleep(2000);
        }
    }
}
