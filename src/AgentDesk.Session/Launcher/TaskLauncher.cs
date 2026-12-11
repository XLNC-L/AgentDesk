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

    /// <summary>
    /// 自检用：只做"注册一个临时任务、立刻删掉"，不拉起任何进程。
    /// <para>
    /// 真实拉起时如果被安全软件或组策略挡住，抛出来的是一句笼统的
    /// <c>HRESULT E_FAIL from a call to a COM component</c>，事后很难判断是环境问题还是代码问题。
    /// 这项自检把同一条 COM 注册路径提前跑一遍，失败时就能直接把原因摆出来。
    /// 注册时置为禁用状态，即便 finally 里删除失败留下残留，也不会被触发。
    /// </para>
    /// </summary>
    /// <param name="detail">成功时的简述，失败时的原始异常消息。</param>
    public static bool Probe(out string detail)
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

            detail = "临时任务注册成功";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.GetBaseException().Message;
            return false;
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
