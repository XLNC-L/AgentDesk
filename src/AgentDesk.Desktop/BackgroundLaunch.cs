using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace AgentDesk.Desktop;

/// <summary>
/// 「登录时自动在后台启动」：一个登录触发的计划任务，最高权限、不弹 UAC，
/// 拉起 <c>AgentDesk.exe --background --from-task</c>。
/// <para>
/// 和 <see cref="AdminLaunch"/> 分开一个任务名，两个开关互不影响：
/// 那个管"平时打开也是管理员"，这个管"登录就有后台服务"。
/// 关掉开关就把这个任务删干净，系统里不留东西。
/// </para>
/// </summary>
internal static class BackgroundLaunch
{
    /// <summary>任务名：别改，改了旧任务会留在系统里没人清。</summary>
    public const string TaskName = "AgentDesk-Background";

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
    /// 建任务：登录时以最高权限拉起"后台常驻"形态的控制台。
    /// 需要管理员权限，没权限会抛。
    /// </summary>
    public static void Install(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            throw new InvalidOperationException("找不到 AgentDesk.exe，没法建后台启动任务。");
        }

        var account = WindowsIdentity.GetCurrent().Name;
        dynamic scheduler = Connect();
        dynamic root = scheduler.GetFolder("\\");
        dynamic definition = scheduler.NewTask(0);

        definition.RegistrationInfo.Author = "AgentDesk";
        definition.RegistrationInfo.Description =
            "登录时在后台启动 AgentDesk，让 agent 不用人开窗口也能直接用（设置里的开关关掉会删掉这个任务）";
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
        // --from-task：认"是被任务拉起来的"，别再自己提权重开一次
        action.Arguments = "--background --from-task";
        action.WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

        // 9 = TASK_TRIGGER_LOGON
        dynamic trigger = definition.Triggers.Create(9);
        trigger.StartBoundary = DateTime.Now.ToString("yyyy-MM-dd") + "T00:00:00";
        try
        {
            trigger.UserId = account;
        }
        catch (Exception ex)
        {
            App.Log("后台任务的登录触发器没写死用户（不影响使用）：" + ex.GetBaseException().Message);
        }

        trigger.Enabled = true;

        // 6 = 建或更新，3 = TASK_LOGON_INTERACTIVE_TOKEN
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
            if (!ex.Message.Contains("找不到", StringComparison.Ordinal)
                && !ex.Message.Contains("cannot find", StringComparison.OrdinalIgnoreCase))
            {
                throw;
            }
        }
    }

    /// <summary>现在就用这个任务把后台服务拉起来（不弹 UAC）。</summary>
    public static bool TryRun()
    {
        try
        {
            dynamic scheduler = Connect();
            dynamic root = scheduler.GetFolder("\\");
            dynamic task = root.GetTask(TaskName);
            task.Run(null);
            App.Log("已通过计划任务拉起后台常驻");
            return true;
        }
        catch (Exception ex)
        {
            App.Log("通过计划任务拉起后台常驻失败：" + ex.GetBaseException().Message);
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
