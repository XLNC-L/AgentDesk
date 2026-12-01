using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AgentDesk.App;

/// <summary>
/// 权限门槛：控制台必须提权运行，不然连子会话模型都建不起来（见 docs/limitations.md）。
/// <para>
/// 主关口是 app.manifest 里的 <c>requireAdministrator</c>——双击就直接由系统弹"是否允许"，
/// 拒绝则进程根本起不来。这里的运行时检查是兜底：万一被某个启动器以 asInvoker 方式拉起，
/// 也要有一句人能看懂的话，而不是闪退。
/// </para>
/// </summary>
internal static class Elevation
{
    /// <summary>当前进程是否已提权。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>弹出"需要管理员权限"提示并等待用户确认（只用于启动期，之后直接退出）。</summary>
    public static void ShowAdminRequired()
    {
        // MessageBox 的宽度跟着最长那行走，长段落会被算得比屏幕还宽、右边直接看不见。
        // 所以这里每行都自己断好（都控制在 30 字以内），不交给它去折。
        MessageBox(
            IntPtr.Zero,
            "AgentDesk 需要管理员权限才能运行。\n\n"
            + "它要创建子会话、把原生画面贴到桌面上，\n"
            + "这些动作在普通权限下会被系统直接拒绝，\n"
            + "所以这次没有启动。\n\n"
            + "请关掉本提示，右键 AgentDesk.App.exe\n"
            + "→「以管理员身份运行」；或者双击后\n"
            + "在系统的「用户账户控制」里点「是」。",
            "AgentDesk · 需要管理员权限",
            MbOk | MbIconError | MbSetForeground | MbTopMost);
    }

    private const uint MbOk = 0x00000000;
    private const uint MbIconError = 0x00000010;
    private const uint MbTopMost = 0x00040000;
    private const uint MbSetForeground = 0x00010000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}
