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

        // 登录瞬间 CrossDeviceResume 会弹一个「Windows 无法访问指定设备」的系统框，
        // 混在桌面上碍事。启动后盯 60 秒，认准那个框关掉，别的不动。
        LogonDialogSweeper.Start();

        // 只声明电源需求。常驻线程不模拟鼠标或键盘输入。
        AgentOps.KeepAwake(enabled: true, seconds: 0);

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
                                    preview = shot.Preview,
                                    width = shot.Width,
                                    height = shot.Height,
                                    desktopWidth = shot.DesktopWidth,
                                    desktopHeight = shot.DesktopHeight,
                                    scale = Math.Round(shot.Scale, 4),
                                    brightness = Math.Round(shot.Brightness, 1),
                                    fingerprint = shot.Fingerprint is { Length: > 0 } finger
                                        ? Convert.ToBase64String(finger)
                                        : null,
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
                        var withValues = arguments.ValueKind == JsonValueKind.Object
                                         && arguments.TryGetProperty("values", out var wv)
                                         && wv.ValueKind == JsonValueKind.True;
                        reply = JsonSerializer.Serialize(
                            new { ok = true, data = AgentOps.DumpUia(depth, max, window, withValues) }, Json);
                    }
                    else if (command == AgentCommands.CaptureAnnotated)
                    {
                        var path = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("path", out var ap)
                                   && ap.ValueKind == JsonValueKind.String
                            ? ap.GetString()!
                            : Path.Combine(Path.GetTempPath(), "agentdesk-annotated.png");
                        var maxWidth = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("maxWidth", out var am)
                            ? am.GetInt32()
                            : 1280;
                        var window = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("window", out var aw)
                                     && aw.ValueKind == JsonValueKind.String
                            ? aw.GetString()
                            : null;
                        var limit = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("limit", out var al)
                            ? al.GetInt32()
                            : 24;
                        var (annotated, elements, truncated) = AgentOps.CaptureAnnotated(path, maxWidth, false, window, limit);
                        reply = JsonSerializer.Serialize(
                            new
                            {
                                ok = true,
                                message = annotated.Describe()
                                          + $"\n图上标了 {elements.Count} 个可操作控件（红框 + 编号）{(truncated ? "，只标了前 " + elements.Count + " 个" : string.Empty)}。"
                                          + "清单里每个元素的 x/y 就是桌面坐标，直接用它去 click；图上的编号只是给你对位用的，别拿图上的像素当坐标。",
                                data = new
                                {
                                    path = annotated.Path,
                                    width = annotated.Width,
                                    height = annotated.Height,
                                    desktopWidth = annotated.DesktopWidth,
                                    desktopHeight = annotated.DesktopHeight,
                                    scale = Math.Round(annotated.Scale, 4),
                                    truncated,
                                    elements,
                                },
                            },
                            Json);
                    }
                    else if (command == AgentCommands.Ocr)
                    {
                        // 自绘界面 UIA 里是空的，只能认屏幕上的字。给的坐标就是桌面坐标。
                        var (ok, message, data) = AgentOps.RecognizeOcr(
                            Str(arguments, "path") ?? Path.Combine(Path.GetTempPath(), "agentdesk-ocr.png"),
                            Str(arguments, "find"),
                            Int(arguments, "maxWidth") is var mw && mw > 0 ? mw : 1600,
                            !arguments.TryGetProperty("annotate", out var an) || an.ValueKind != JsonValueKind.False,
                            Str(arguments, "window"),
                            Int(arguments, "pid"));
                        reply = JsonSerializer.Serialize(new { ok, message, data }, Json);
                    }
                    else if (command == AgentCommands.UiaClick)
                    {
                        var (ok, message, data) = AgentOps.UiaClick(
                            Str(arguments, "name"),
                            Str(arguments, "automationId"),
                            Str(arguments, "window"),
                            Str(arguments, "type"),
                            Int(arguments, "index"),
                            Str(arguments, "action"));
                        reply = JsonSerializer.Serialize(new { ok, message, data }, Json);
                    }
                    else if (command == AgentCommands.WaitUia)
                    {
                        var (ok, message, data) = AgentOps.WaitUia(
                            Str(arguments, "name"),
                            Str(arguments, "automationId"),
                            Str(arguments, "window"),
                            Str(arguments, "type"),
                            Int(arguments, "timeoutMs") is 0 ? 8000 : Int(arguments, "timeoutMs"),
                            Int(arguments, "intervalMs") is 0 ? 250 : Int(arguments, "intervalMs"),
                            Bool(arguments, "disappear"));
                        reply = JsonSerializer.Serialize(new { ok, message, data }, Json);
                    }
                    else if (command == AgentCommands.UiaSet)
                    {
                        var (ok, message, data) = AgentOps.UiaSet(
                            Str(arguments, "name"),
                            Str(arguments, "automationId"),
                            Str(arguments, "window"),
                            Str(arguments, "type"),
                            Int(arguments, "index"),
                            Str(arguments, "value"),
                            Str(arguments, "range"),
                            Str(arguments, "toggle"),
                            Str(arguments, "expand"),
                            Bool(arguments, "scrollIntoView"));
                        reply = JsonSerializer.Serialize(new { ok, message, data }, Json);
                    }
                    else if (command == AgentCommands.Ps)
                    {
                        var rows = AgentOps.ListProcesses(Str(arguments, "name"));
                        reply = JsonSerializer.Serialize(new { ok = true, data = rows }, Json);
                    }
                    else if (command == AgentCommands.Kill)
                    {
                        var (ok, message) = AgentOps.KillProcess(
                            Int(arguments, "pid"),
                            Str(arguments, "name"),
                            Bool(arguments, "all"),
                            Bool(arguments, "force"),
                            Bool(arguments, "tree"));
                        reply = JsonSerializer.Serialize(new { ok, message }, Json);
                    }
                    else if (command == AgentCommands.JobRun)
                    {
                        var (ok, message, data) = AgentOps.JobRun(
                            Str(arguments, "path"),
                            Str(arguments, "args") ?? Str(arguments, "arguments"),
                            Int(arguments, "timeout"));
                        reply = JsonSerializer.Serialize(new { ok, message, data }, Json);
                    }
                    else if (command == AgentCommands.JobList)
                    {
                        reply = JsonSerializer.Serialize(new { ok = true, data = AgentOps.ListJobs() }, Json);
                    }
                    else if (command == AgentCommands.JobOutput)
                    {
                        var (ok, message, data) = AgentOps.JobOutput(
                            Int(arguments, "id"),
                            Int(arguments, "offset"),
                            Int(arguments, "tail"));
                        reply = JsonSerializer.Serialize(new { ok, message, data }, Json);
                    }
                    else if (command == AgentCommands.JobCancel)
                    {
                        var (ok, message) = AgentOps.JobCancel(Int(arguments, "id"));
                        reply = JsonSerializer.Serialize(new { ok, message }, Json);
                    }
                    else if (command == AgentCommands.Display)
                    {
                        var width = (uint)Math.Max(0, Int(arguments, "width"));
                        var height = (uint)Math.Max(0, Int(arguments, "height"));
                        var bits = (uint)Math.Max(0, Int(arguments, "bits"));
                        var hz = (uint)Math.Max(0, Int(arguments, "hz"));

                        var (ok, message, data) = Bool(arguments, "reset")
                            ? AgentOps.ResetDisplay()
                            : width == 0 && height == 0 && bits == 0 && hz == 0
                                ? AgentOps.DisplayInfo()
                                : AgentOps.SetDisplay(width, height, bits, hz);

                        reply = JsonSerializer.Serialize(new { ok, message, data }, Json);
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

    private static string? Str(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Int(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : 0;

    private static bool Bool(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;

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
