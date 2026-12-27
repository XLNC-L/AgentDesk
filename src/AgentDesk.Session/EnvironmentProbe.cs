using System.Runtime.InteropServices;
using AgentDesk.Core.Contract;
using AgentDesk.Session.Interop;
using AgentDesk.Session.Launcher;
using Microsoft.Win32;

namespace AgentDesk.Session;

/// <summary>
/// 环境自检：把"子会话能不能建起来"的前置条件逐条查一遍，并把结果整理成可以直接显示的清单。
/// <para>只读检查为主；<see cref="EnvironmentItemDto.Fixable"/> 为 true 的项才由 <see cref="Fix"/> 修改系统状态。
/// 检查项与提示文案的写法参考了 BetterGI 桌面分身的环境检查（GPL-3.0，仅参考语义，代码为本项目自写）。</para>
/// </summary>
public sealed class EnvironmentProbe
{
    private const string TermServiceKey = @"SYSTEM\CurrentControlSet\Services\TermService";
    private const string PolicyRdpKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string LocalRdpKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string WindowsVersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string PasswordLessKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device";

    /// <summary>检查清单：id 与中性标题。控制台先用它摆出"待检查"的行，再逐条问结果。</summary>
    public static IReadOnlyList<EnvironmentPlanItemDto> Plan { get; } = new EnvironmentPlanItemDto[]
    {
        new("elevated", "管理员权限"),
        new("child-session-api", "系统版本支持"),
        new("child-sessions-enabled", "子会话能力"),
        new("single-session", "每用户会话限制"),
        new("task-launch", "计划任务拉起"),
        new("termservice", "远程桌面服务"),
        new("rdp-host", "远程桌面主机开关"),
        new("edition", "系统版本"),
        new("residual-session", "子会话占用"),
        new("passwordless", "Windows Hello 登录配置"),
    };

    /// <summary>只跑一项。id 不在清单里就抛异常，调用方转成错误响应。</summary>
    public EnvironmentItemDto Check(string id, int currentSessionId = 0) => id switch
    {
        "elevated" => CheckElevated(),
        "child-session-api" => CheckChildSessionApi(),
        "child-sessions-enabled" => CheckChildSessionsEnabled(),
        "single-session" => CheckSingleSession(),
        "task-launch" => CheckTaskLaunch(),
        "termservice" => CheckTermService(),
        "rdp-host" => CheckRdpHost(),
        "edition" => CheckEdition(),
        "residual-session" => CheckResidualSession(currentSessionId),
        "passwordless" => CheckPasswordLess(),
        _ => throw new ArgumentException($"没有这项检查：{id}"),
    };

    /// <summary>收集全部检查项。读取失败（键不存在、无权限）不抛异常，按"没查到"处理。</summary>
    /// <param name="currentSessionId">Host 自己正在使用的会话 id（0 表示没有），用来区分"会话被自己占着"和"残留"。</param>
    public EnvironmentReportDto Collect(int currentSessionId = 0)
    {
        var items = Plan.Select(plan => Check(plan.Id, currentSessionId)).ToList();

        return new EnvironmentReportDto(
            ChildSessionApi.IsElevated(),
            AppContext.BaseDirectory,
            items);
    }

    /// <summary>按 Id 执行修复。返回说明文本，失败时抛异常由调用方转成错误响应。</summary>
    public string Fix(string id)
    {
        switch (id)
        {
            case "child-sessions-enabled":
                if (!ChildSessionApi.Enable())
                {
                    throw new InvalidOperationException("开启子会话能力失败（需要管理员权限）。");
                }
                return "已开启子会话能力。";
            case "single-session":
                EnsureSessionPolicy();
                return "已检查本机每用户会话限制。";
            case "termservice-stopped":
                StartTermService();
                return "已请求启动远程桌面服务。";
            default:
                throw new InvalidOperationException($"这项没有一键修复：{id}");
        }
    }

    private const string SingleSession = "fSingleSessionPerUser";

    internal static EnvironmentItemDto SessionLimit(uint? policy, uint? local)
    {
        var blocked = policy == 1;
        var repair = policy is null && local == 1;
        return new("single-session", blocked ? "blocked" : repair ? "warning" : "ok", "每用户会话限制",
            blocked ? "组策略限制每位用户只能有一个会话" : repair ? "本机限制了每用户会话数" : "未发现单会话限制",
            blocked ? "请联系管理员确认远程桌面会话策略。AgentDesk 不会覆盖组策略。" :
            repair ? "创建分身前将把本机 fSingleSessionPerUser 从 1 调整为 0。这是整台电脑的远程桌面设置。" :
            "无需调整本机远程桌面设置。", repair);
    }

    private static EnvironmentItemDto CheckSingleSession() =>
        SessionLimit(ReadDword(PolicyRdpKey, SingleSession), ReadDword(LocalRdpKey, SingleSession));

    internal static void EnsureSessionPolicy(Action<string>? log = null)
    {
        var item = CheckSingleSession();
        if (item.Level == "blocked") throw new InvalidOperationException(item.Summary + "。" + item.Detail);
        if (!item.Fixable) return;
        using var key = Registry.LocalMachine.OpenSubKey(LocalRdpKey, writable: true)
            ?? throw new InvalidOperationException("无法打开远程桌面设置，请运行环境自检。");
        if (key.GetValue(SingleSession) is not 1 || ReadDword(PolicyRdpKey, SingleSession) != null) return;
        key.SetValue(SingleSession, 0, RegistryValueKind.DWord);
        if (key.GetValue(SingleSession) is not 0) throw new InvalidOperationException("本机单会话限制仍然生效，请运行环境自检。");
        log?.Invoke("本机 fSingleSessionPerUser 已从 1 调整为 0，组策略未修改");
    }

    // ---------------- 各项检查 ----------------

    private static EnvironmentItemDto CheckElevated()
    {
        var elevated = ChildSessionApi.IsElevated();
        return new EnvironmentItemDto(
            "elevated",
            elevated ? "ok" : "blocked",
            "管理员权限",
            elevated ? "Host 以管理员身份运行（创建子会话、屏蔽输入都需要）" : "Host 没有管理员权限，创建子会话必然失败",
            elevated
                ? "Host 的清单里写着 requireAdministrator，每次启动都会弹一次 UAC 授权——这是系统行为，无法绕过。"
                : "控制台本身不需要管理员；只有 AgentDesk.Host.exe 需要。请用「启动后台服务」按钮重新拉起，并在 UAC 弹窗里点「是」。",
            Fixable: false);
    }

    private static EnvironmentItemDto CheckChildSessionApi()
    {
        try
        {
            _ = ChildSessionApi.IsEnabled(out _);
            return new EnvironmentItemDto(
                "child-session-api",
                "ok",
                "系统版本支持",
                "系统提供 Child Session 接口（WTSEnableChildSessions）",
                "Windows 10 1803 起提供该接口，家庭版虽然也导出但实际不可用。",
                Fixable: false);
        }
        catch (EntryPointNotFoundException)
        {
            return new EnvironmentItemDto(
                "child-session-api",
                "blocked",
                "系统版本过低",
                "当前系统没有 Child Session 接口，任何设置都开不出子会话",
                "桌面分身依赖 Windows 10 1803 起提供的 WTSEnableChildSessions。更早的系统没有这个导出。处理：升级系统。",
                Fixable: false);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new EnvironmentItemDto(
                "child-session-api",
                "notice",
                "系统版本支持",
                "查询失败：" + exception.Message,
                "查询失败不影响后续流程，真正的错误会在连接会话时抛出。",
                Fixable: false);
        }
    }

    private static EnvironmentItemDto CheckChildSessionsEnabled()
    {
        var enabled = ChildSessionApi.IsEnabled(out var value) && value;
        return new EnvironmentItemDto(
            "child-sessions-enabled",
            enabled ? "ok" : "warning",
            "子会话能力",
            enabled ? "已开启" : "未开启：建不出子会话",
            enabled
                ? "这个开关是整机设置，Host 每次启动也会确保它处于开启状态。"
                : "处理：在环境自检里点「修复」，Host 会调用 WTSEnableChildSessions(true)。",
            Fixable: !enabled);
    }

    /// <summary>
    /// 计划任务拉起：真跑一遍"注册临时任务、立刻删掉"，不拉起任何进程。
    /// <para>
    /// 子会话建起来之后，Agent 要靠计划任务以指定会话身份启动；这一步被挡住时，
    /// 会话照样能建、能登录，却停在「拉起后目标进程始终未出现」，日志里只留一句
    /// 笼统的 COM E_FAIL。前面八项都查不到这里，所以单列一项。
    /// </para>
    /// </summary>
    private static EnvironmentItemDto CheckTaskLaunch()
    {
        var ok = TaskLauncher.Probe(out var detail);

        return new EnvironmentItemDto(
            "task-launch",
            ok ? "ok" : "blocked",
            "计划任务拉起",
            ok
                ? "能注册临时计划任务（把 Agent 塞进子会话靠的就是它）"
                : "注册临时计划任务失败：" + detail,
            ok
                ? "子会话建好之后，Agent 靠一个隐藏的临时计划任务以指定会话身份启动，确认成功就立刻删掉。"
                  + "这项通过只代表注册接口可用，真正的拉起仍会在建会话之后回查进程。"
                : "这项由一个独立的短命子进程去试注册，失败了也只影响它自己，不会波及正在运行的 Host。"
                  + "常见原因：安全软件的主动防御拦截了创建计划任务（360、火绒、企业管控等），或组策略禁止创建任务。"
                  + "处理：把 AgentDesk 加入安全软件信任区，或在组策略里放开「任务计划程序」，改完点「再试一次」。"
                  + "这项失败时的典型现象是：会话能建起来也能登录，但停在「拉起后目标进程始终未出现」。",
            Fixable: false);
    }

    private static EnvironmentItemDto CheckTermService()
    {
        var state = ServiceQuery.QueryState("TermService");
        var startType = ReadDword(TermServiceKey, "Start");

        if (state == 4)
        {
            return new EnvironmentItemDto(
                "termservice",
                "ok",
                "远程桌面服务",
                "TermService 正在运行",
                "子会话靠 TermService 的 RDP 监听器承载，服务不在就跑不起来。",
                Fixable: false);
        }

        if (state == 1)
        {
            return new EnvironmentItemDto(
                "termservice",
                "warning",
                "远程桌面服务未运行",
                "TermService 处于停止状态，分身无法建立会话",
                "处理：点「修复」让 Host 启动服务；如果启动后立刻又停下，去看系统日志里 TermService 的错误。",
                Fixable: true);
        }

        if (startType == 4)
        {
            return new EnvironmentItemDto(
                "termservice",
                "warning",
                "远程桌面服务被禁用",
                "启动类型是「禁用」，系统不会自动把它拉起来",
                "处理：把 TermService 启动类型改回「手动」或「自动」再启动。改启动类型属于系统设置，AgentDesk 不会替你改。",
                Fixable: false);
        }

        return new EnvironmentItemDto(
            "termservice",
            "notice",
            "远程桌面服务",
            $"TermService 状态码 {state}",
            "既不在运行也不是停止，可能正在启停中。稍后重试自检。",
            Fixable: false);
    }

    private static EnvironmentItemDto CheckRdpHost()
    {
        // 组策略优先：策略里写 1 会盖掉本机设置。
        var deny = ReadDword(PolicyRdpKey, "fDenyTSConnections") ?? ReadDword(LocalRdpKey, "fDenyTSConnections");
        return deny switch
        {
            null => new EnvironmentItemDto(
                "rdp-host",
                "notice",
                "远程桌面主机开关",
                "读不到 fDenyTSConnections，按默认未关闭处理",
                "默认值是 0（允许远程连接）。读不到通常是键不存在，不影响子会话。",
                Fixable: false),
            1 => new EnvironmentItemDto(
                "rdp-host",
                "warning",
                "远程桌面主机已关闭",
                "fDenyTSConnections = 1，RDP 监听器不工作",
                "处理：设置 → 系统 → 远程桌面，打开「启用远程桌面」；或把 fDenyTSConnections 改为 0。这是系统开关，AgentDesk 不会替你改。",
                Fixable: false),
            _ => new EnvironmentItemDto(
                "rdp-host",
                "ok",
                "远程桌面主机开关",
                "fDenyTSConnections = 0（允许远程连接）",
                "本机与组策略都没有关闭远程桌面主机。",
                Fixable: false),
        };
    }

    private static EnvironmentItemDto CheckEdition()
    {
        var product = ReadString(WindowsVersionKey, "ProductName") ?? "未知";
        var edition = ReadString(WindowsVersionKey, "EditionID") ?? string.Empty;
        var build = ReadString(WindowsVersionKey, "CurrentBuild") ?? "?";

        // ProductName 在 Windows 11 上也写着 "Windows 10 Pro"（系统没改过这个字段），
        // 直接打印出去会让人以为装错了系统。按 build 判主版本，再用 DisplayVersion 补发布代号。
        var displayVersion = ReadString(WindowsVersionKey, "DisplayVersion");
        var friendly = DescribeEdition(product, edition, build, displayVersion);

        var home = edition.Contains("Home", StringComparison.OrdinalIgnoreCase)
                   || product.Contains("Home", StringComparison.OrdinalIgnoreCase)
                   || product.Contains("家庭", StringComparison.Ordinal);

        return new EnvironmentItemDto(
            "edition",
            home ? "blocked" : "ok",
            "系统版本",
            $"{friendly}（{edition}）build {build}",
            home
                ? "家庭版没有可用的子会话能力（WTSEnableChildSessions 无效）。处理：升级到专业版及以上。"
                : "专业版及以上才具备子会话能力；版本号仅供参考。",
            Fixable: false);
    }

    /// <summary>
    /// 拼一句人看得懂的版本名：主版本按 build 判（22000 起是 Windows 11），
    /// 版本名按 EditionID 翻，最后挂上 DisplayVersion（24H2 / 26H2 这种）。
    /// </summary>
    private static string DescribeEdition(string product, string edition, string build, string? displayVersion)
    {
        var major = int.TryParse(build, out var number) && number >= 22000 ? "Windows 11" : product;

        var name = edition switch
        {
            _ when edition.Contains("Professional", StringComparison.OrdinalIgnoreCase) => "Pro",
            _ when edition.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) => "Enterprise",
            _ when edition.Contains("Education", StringComparison.OrdinalIgnoreCase) => "Education",
            _ when edition.Contains("Home", StringComparison.OrdinalIgnoreCase)
                   || edition.Contains("Core", StringComparison.OrdinalIgnoreCase) => "Home",
            _ => string.Empty,
        };

        var text = name.Length == 0 ? major : $"{major} {name}";
        return string.IsNullOrWhiteSpace(displayVersion) ? text : $"{text} {displayVersion}";
    }

    private static EnvironmentItemDto CheckResidualSession(int currentSessionId)
    {
        if (!ChildSessionApi.TryGetId(out var sessionId))
        {
            return new EnvironmentItemDto(
                "residual-session",
                "ok",
                "子会话占用",
                "当前没有子会话",
                "每个用户同一时间只有一个子会话名额，现在是空的。",
                Fixable: false);
        }

        var state = ChildSessionApi.GetStateName(sessionId);
        var processes = ChildSessionApi.GetProcessNames(sessionId);

        if (sessionId == currentSessionId)
        {
            return new EnvironmentItemDto(
                "residual-session",
                "ok",
                "子会话占用",
                $"会话 {sessionId} 是 Host 自己正在用的（{state}），进程 {processes.Count} 个",
                "这个会话由 Host 持有，不是残留，不需要处理。",
                Fixable: false);
        }

        var owner = ResidualSessionPolicy.Detect(processes);
        if (owner == ResidualOwner.BetterGenshinImpact)
        {
            return new EnvironmentItemDto(
                "residual-session",
                "warning",
                "子会话被 BetterGI 占用",
                $"会话 {sessionId}（{state}）里有 BetterGI 桌面分身",
                ResidualSessionPolicy.Describe(owner, sessionId),
                Fixable: false);
        }

        return new EnvironmentItemDto(
            "residual-session",
            "notice",
            "已有子会话",
            $"会话 {sessionId} 处于 {state}，进程 {processes.Count} 个",
            "这是上一次运行留下的会话。Host 启动时会先注销它再建新的，不需要手动处理。",
            Fixable: false);
    }

    private static EnvironmentItemDto CheckPasswordLess()
    {
        var value = ReadDword(PasswordLessKey, "DevicePasswordLessBuildVersion");
        return new EnvironmentItemDto(
            "passwordless",
            "notice",
            "Windows Hello 登录配置",
            $"DevicePasswordLessBuildVersion = {value?.ToString() ?? "读取不到"}（仅供参考）",
            "这个值不能用来判断桌面分身能否登录：值为 2 的环境也可能正常连接。"
            + "真的遇到「密码登录被拒」时，到 设置 → 帐户 → 登录选项 核实 Windows Hello 设置。",
            Fixable: false);
    }

    // ---------------- 注册表与 SCM ----------------

    private static uint? ReadDword(string path, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path, writable: false);
            return key?.GetValue(name) is int value ? (uint)value : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ReadString(string path, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path, writable: false);
            return key?.GetValue(name) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void StartTermService()
    {
        var started = ServiceQuery.Start("TermService");
        if (!started)
        {
            throw new InvalidOperationException("启动远程桌面服务失败。");
        }
    }

    /// <summary>advapi32 的最小封装：只查状态、只启动，不碰启动类型（改类型属于系统级设置）。</summary>
    private static class ServiceQuery
    {
        private const int ScManagerConnect = 0x0001;
        private const int ServiceQueryStatus = 0x0004;
        private const int ServiceStart = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
        {
            public int ServiceType;
            public int CurrentState;
            public int ControlsAccepted;
            public int Win32ExitCode;
            public int ServiceSpecificExitCode;
            public int CheckPoint;
            public int WaitHint;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, int access);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenService(IntPtr database, string serviceName, int access);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool StartService(IntPtr service, int argumentCount, string[]? arguments);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr handle);

        /// <summary>返回 SCM 状态码（1 停止 / 4 运行 / 其它过渡态）；查不到返回 0。</summary>
        public static int QueryState(string serviceName)
        {
            var scm = OpenSCManager(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero)
            {
                return 0;
            }

            var service = OpenService(scm, serviceName, ServiceQueryStatus);
            try
            {
                if (service == IntPtr.Zero)
                {
                    return 0;
                }

                return QueryServiceStatus(service, out var status) ? status.CurrentState : 0;
            }
            finally
            {
                if (service != IntPtr.Zero)
                {
                    CloseServiceHandle(service);
                }
                CloseServiceHandle(scm);
            }
        }

        public static bool Start(string serviceName)
        {
            var scm = OpenSCManager(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero)
            {
                return false;
            }

            var service = OpenService(scm, serviceName, ServiceQueryStatus | ServiceStart);
            try
            {
                if (service == IntPtr.Zero)
                {
                    return false;
                }

                // 已经在跑也算成功，避免竞态下的无谓报错。
                if (QueryServiceStatus(service, out var status) && status.CurrentState == 4)
                {
                    return true;
                }

                return StartService(service, 0, null);
            }
            finally
            {
                if (service != IntPtr.Zero)
                {
                    CloseServiceHandle(service);
                }
                CloseServiceHandle(scm);
            }
        }
    }
}
