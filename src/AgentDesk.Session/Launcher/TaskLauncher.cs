using System.Diagnostics;
using System.Security.Principal;

namespace AgentDesk.Session.Launcher;

/// <summary>
/// 用计划任务把一个程序拉进指定会话。
/// <para>
/// 原理：`Process.Start` 只能在调用者自己的会话里创建进程；跨会话必须由任务计划程序
/// 以 <c>TASK_RUN_USE_SESSION_ID</c> 标志 <c>RunEx</c> 执行。
/// </para>
/// </summary>
public sealed class TaskLauncher
{
    private readonly Action<string> _log;

    public TaskLauncher(Action<string> log)
    {
        _log = log;
    }

    /// <summary>
    /// 在指定会话内启动程序，返回临时任务名（调用方负责在确认成功后删除）。
    /// </summary>
    public string LaunchInSession(uint sessionId, string path, string arguments, string? workingDirectory)
    {
        var taskName = "AgentDesk-Launch-" + Guid.NewGuid().ToString("N");
        var account = WindowsIdentity.GetCurrent().Name;

        Type? schedulerType = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("本机没有任务计划程序 COM（Schedule.Service）。");

        dynamic scheduler = Activator.CreateInstance(schedulerType)!;
        scheduler.Connect();
        dynamic root = scheduler.GetFolder("\\");
        dynamic definition = scheduler.NewTask(0);

        definition.RegistrationInfo.Author = "AgentDesk";
        definition.RegistrationInfo.Description = "把 AgentDesk.Agent 拉进子会话（临时任务，成功后自动删除）";
        definition.Settings.Enabled = true;
        definition.Settings.Hidden = true;
        definition.Settings.AllowDemandStart = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = "PT0S";

        definition.Principal.UserId = account;
        definition.Principal.LogonType = 3; // InteractiveToken：在当前用户的交互令牌下运行
        definition.Principal.RunLevel = 1;  // Highest：需要管理员才能设置

        dynamic action = definition.Actions.Create(0);
        action.Path = path;
        action.Arguments = arguments;
        action.WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(path) ?? string.Empty;

        dynamic registered = root.RegisterTaskDefinition(taskName, definition, 2, account, null, 3, null);
        registered.RunEx(null, 4 /* TASK_RUN_USE_SESSION_ID */, (int)sessionId, null);

        _log($"已请求在会话 {sessionId} 启动 {Path.GetFileName(path)}（任务 {taskName}）");
        return taskName;
    }

    /// <summary>探针子进程的启动参数。Host 收到这个参数时只跑一次注册就退出。</summary>
    public const string ProbeArgument = "--probe-task";

    /// <summary>
    /// 自检用：起一个短命子进程去注册临时任务，只看它的退出码，不在本进程里碰 COM。
    /// <para>
    /// 必须放子进程里做。实测过一次：同样的 COM 序列在 Host 进程内执行时，Host 无声消失
    /// （没有转储、没有事件日志、没有收尾日志），而独立进程跑同一段代码只是抛异常。
    /// 安全软件拦截"创建计划任务"时经常是直接结束进程，放在 Host 里跑等于拿正在服务的那条命去试。
    /// 子进程被杀，父进程照样能拿到非零退出码，那本身就是"被拦截"的确凿证据。
    /// </para>
    /// </summary>
    /// <param name="detail">成功时的简述，失败时的原因（含子进程退出码）。</param>
    public static bool Probe(out string detail)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            detail = "取不到当前程序路径，无法启动探针子进程";
            return false;
        }

        try
        {
            var info = new ProcessStartInfo(exe, ProbeArgument)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };

            using var child = Process.Start(info);
            if (child is null)
            {
                detail = "探针子进程没能启动";
                return false;
            }

            if (!child.WaitForExit(15000))
            {
                try
                {
                    child.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // 杀不掉就算了，结论仍然是超时。
                }

                detail = "探针子进程 15 秒没有返回（可能被安全软件挂起或正在等待人工确认）";
                return false;
            }

            var output = (child.StandardOutput.ReadToEnd() + child.StandardError.ReadToEnd()).Trim();

            if (child.ExitCode == 0)
            {
                detail = output.Length == 0 ? "临时任务注册成功" : output;
                return true;
            }

            if (child.ExitCode == 2)
            {
                detail = output.Length == 0 ? "注册临时计划任务失败（没有返回原因）" : output;
                return false;
            }

            // 不是约定的退出码：多半是被外部终止（访问冲突 0xC0000005、被安全软件结束等）。
            detail = $"探针子进程异常结束（退出码 0x{child.ExitCode:X8}）"
                     + (output.Length == 0 ? "，没有任何输出" : "：" + output);
            return false;
        }
        catch (Exception ex)
        {
            detail = "启动探针子进程失败：" + ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>探针子进程的入口：只做一次"注册临时任务、立刻删掉"，用退出码回报结果。</summary>
    public static int RunProbeWorker()
    {
        var taskName = "AgentDesk-Probe-" + Guid.NewGuid().ToString("N");

        try
        {
            var account = WindowsIdentity.GetCurrent().Name;

            Type? schedulerType = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("本机没有任务计划程序 COM（Schedule.Service）。");

            dynamic scheduler = Activator.CreateInstance(schedulerType)!;
            scheduler.Connect();
            dynamic root = scheduler.GetFolder("\\");
            dynamic definition = scheduler.NewTask(0);

            definition.RegistrationInfo.Author = "AgentDesk";
            definition.RegistrationInfo.Description = "AgentDesk 自检临时任务（创建后立即删除）";
            definition.Settings.Enabled = false;
            definition.Settings.Hidden = true;
            definition.Settings.AllowDemandStart = false;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT0S";

            // 和真正拉起时保持一致的权限与登录方式，否则测出来的结论不算数。
            definition.Principal.UserId = account;
            definition.Principal.LogonType = 3; // InteractiveToken
            definition.Principal.RunLevel = 1;  // Highest：需要管理员才能设置

            dynamic action = definition.Actions.Create(0);
            action.Path = "cmd.exe";
            action.Arguments = "/c exit 0";

            root.RegisterTaskDefinition(taskName, definition, 2, account, null, 3, null);

            // 子进程没有自己的控制台，这三行是写给父进程的重定向管道。
            Console.Out.WriteLine("临时任务注册成功");
            Console.Out.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Out.WriteLine(ex.GetBaseException().Message);
            Console.Out.Flush();
            return 2;
        }
        finally
        {
            // 用现成的 Delete：它自己吞异常，且不依赖上面那几个 COM 对象。
            new TaskLauncher(_ => { }).Delete(taskName);
        }
    }

    /// <summary>删除临时任务。失败只记日志，不抛异常。</summary>
    public void Delete(string taskName)
    {
        if (string.IsNullOrEmpty(taskName))
        {
            return;
        }

        try
        {
            Type? schedulerType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedulerType is null)
            {
                return;
            }

            dynamic scheduler = Activator.CreateInstance(schedulerType)!;
            scheduler.Connect();
            dynamic root = scheduler.GetFolder("\\");
            root.DeleteTask(taskName, 0);
            _log($"已清理临时任务 {taskName}");
        }
        catch (Exception ex)
        {
            _log($"清理临时任务失败：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>回查目标进程是否真的出现在该会话。</summary>
    public static bool IsRunning(uint sessionId, string exePath)
    {
        var name = Path.GetFileNameWithoutExtension(exePath);
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (process.SessionId == sessionId)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // 忽略枚举竞态。
            }
        }

        return false;
    }
}
