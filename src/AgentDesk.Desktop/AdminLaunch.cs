using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace AgentDesk.Desktop;

/// <summary>
/// 「永久管理员权限」：用一个登录时触发的计划任务把 AgentDesk 以最高权限拉起来，
/// 这样以后每次开机都是管理员身份，不必每次点 UAC。
/// <para>
/// 只碰自己建的那一个任务（名字固定），删的时候也只删它。开关关掉就把任务删干净。
/// </para>
/// </summary>
internal static class AdminLaunch
{
    /// <summary>任务名：别改，改了旧任务会留在系统里没人清。</summary>
    public const string TaskName = "AgentDesk-Elevated";

    /// <summary>当前进程是不是管理员。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>任务在不在（不看它是否正在跑）。</summary>
    public static bool IsInstalled()
    {
        try
        {
            dynamic scheduler = Connect();
            dynamic root = scheduler.GetFolder("\\");
            root.GetTask(TaskName);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 建任务：登录时以当前用户 + 最高权限启动 AgentDesk，带 <c>--from-task</c>
    /// （这个参数只是用来认"这次是被任务拉起来的"，好避开"没提权就再拉一次"的循环）。
    /// 需要管理员权限，没权限会抛。
    /// </summary>
    public static void Install(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            throw new InvalidOperationException("找不到 AgentDesk.exe，没法建开机任务。");
        }

        var account = WindowsIdentity.GetCurrent().Name;
        dynamic scheduler = Connect();
        dynamic root = scheduler.GetFolder("\\");
        dynamic definition = scheduler.NewTask(0);

        definition.RegistrationInfo.Author = "AgentDesk";
        definition.RegistrationInfo.Description =
            "以管理员身份启动 AgentDesk（永久管理员权限开关建的，关掉开关会删掉这个任务）";
        definition.Settings.Enabled = true;
        definition.Settings.Hidden = false;
        definition.Settings.AllowDemandStart = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = "PT0S";
        definition.Settings.MultipleInstances = 2; // IgnoreNew：重复触发直接忽略，绝不把正在跑的那个杀掉

        definition.Principal.UserId = account;
        definition.Principal.LogonType = 3; // InteractiveToken
        definition.Principal.RunLevel = 1;  // Highest：管理员

        dynamic action = definition.Actions.Create(0);
        action.Path = exePath;
        action.Arguments = "--from-task";
        action.WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

        // 9 = TASK_TRIGGER_LOGON（1 是 TASK_TRIGGER_TIME，写错就成"只在某天某时跑一次"）
        dynamic trigger = definition.Triggers.Create(9);

        // 登录触发器的 StartBoundary 不给值，注册时会报 "StartBoundary 格式不对"，
        // 给个今天零点就行（表示这个触发规则从此刻起有效）。
        trigger.StartBoundary = DateTime.Now.ToString("yyyy-MM-dd") + "T00:00:00";
        // ILogonTrigger 的 UserId 不是每个系统版本都能通过 IDispatch 晚绑定写进去
        // （实测 23H2 上会抛 "does not contain a definition for 'UserId'"）。
        // 写不进去就当"任何用户登录都触发"——任务主体还是当前用户，功能不受影响。
        try
        {
            trigger.UserId = account;
        }
        catch (Exception ex)
        {
            App.Log("登录触发器没写死用户（不影响使用）：" + ex.GetBaseException().Message);
        }

        trigger.Enabled = true;

        // 6 = 建或更新（TASK_CREATE_OR_UPDATE），3 = TASK_LOGON_INTERACTIVE_TOKEN
        root.RegisterTaskDefinition(TaskName, definition, 6, account, null, 3, null);
    }

    /// <summary>删任务。没装也算成功。</summary>
    public static void Uninstall()
    {
        try
        {
            dynamic scheduler = Connect();
            dynamic root = scheduler.GetFolder("\\");
            root.DeleteTask(TaskName, 0);
        }
        catch (Exception ex)
        {
            // 任务本不存在是最常见的情况，不当错误往上报。
            if (!ex.Message.Contains("找不到", StringComparison.Ordinal)
                && !ex.Message.Contains("cannot find", StringComparison.OrdinalIgnoreCase))
            {
                throw;
            }
        }
    }

    /// <summary>
    /// 现在就用这个任务把 AgentDesk 以管理员身份拉起来（不弹 UAC）。
    /// 返回 true 表示已经发出启动请求。
    /// </summary>
    public static bool TryRun()
    {
        try
        {
            dynamic scheduler = Connect();
            dynamic root = scheduler.GetFolder("\\");
            dynamic task = root.GetTask(TaskName);
            task.Run(null);
            App.Log("已通过计划任务以管理员身份启动 AgentDesk");
            return true;
        }
        catch (Exception ex)
        {
            App.Log("通过计划任务提权失败：" + ex.GetBaseException().Message);
            return false;
        }
    }

    /// <summary>任务里记的可执行文件路径（装过才有）。</summary>
    public static string? InstalledPath()
    {
        try
        {
            dynamic scheduler = Connect();
            dynamic root = scheduler.GetFolder("\\");
            dynamic task = root.GetTask(TaskName);
            dynamic actions = task.Definition.Actions;
            return actions.Count > 0 ? (string)actions.Item(1).Path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>用 schtasks 兜底看一眼（COM 被策略挡住时的诊断手段）。</summary>
    public static string QueryText()
    {
        try
        {
            var info = new ProcessStartInfo("schtasks.exe", $"/Query /TN {TaskName} /V /FO LIST")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info);
            if (process is null)
            {
                return "启动 schtasks 失败";
            }

            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit(4000);
            return output.Trim();
        }
        catch (Exception ex)
        {
            return "查询失败：" + ex.Message;
        }
    }

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("本机没有任务计划程序 COM（Schedule.Service）。");
        dynamic scheduler = Activator.CreateInstance(type)!;
        scheduler.Connect();
        return scheduler;
    }
}
