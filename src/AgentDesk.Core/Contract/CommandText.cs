namespace AgentDesk.Core.Contract;

/// <summary>
/// 把命令名翻成人话。控制台顶部状态行和命令行工具的 status 都用这一份，
/// 免得两边各写一套、时间一长就说得不一样。
/// </summary>
public static class CommandText
{
    public static string Describe(string? command) => command switch
    {
        "agentClick" => "正在点击",
        "agentDrag" => "正在拖拽",
        "agentClipboardGet" => "正在读剪贴板",
        "agentClipboardSet" => "正在写剪贴板",
        "pushFile" => "正在投放文件",
        "agentType" => "正在输入文字",
        "agentKey" => "正在按键",
        "agentMove" => "正在移动鼠标",
        "agentWheel" => "正在滚动",
        "agentCapture" => "正在截屏",
        "agentWindows" => "正在查窗口",
        "agentUia" => "正在读控件树",
        "agentShell" => "正在启动程序",
        "agentPs" => "正在列进程",
        "agentKill" => "正在结束进程",
        "agentUiaSet" => "正在写控件值",
        "agentJobRun" => "正在起后台作业",
        "agentJobList" => "正在列作业",
        "agentJobOutput" => "正在取作业输出",
        "agentJobCancel" => "正在取消作业",
        "agentDisplay" => "正在调整分辨率",
        "agentUiaClick" => "正在按控件点击",
        "agentWaitUia" => "正在等控件出现",
        "agentCaptureAnnotated" => "正在标控件截图",
        "agentWindow" => "正在调窗口",
        "agentKeepAwake" => "正在设置保持唤醒",
        "pullFile" => "正在取回文件",
        "watchdog" => "正在设置看门狗",
        "snapshot" => "正在抓帧",
        "start" => "启动会话",
        "logoff" => "注销会话",
        "shutdown" => "退出后台服务",
        "watchMode" => "正在切换观看模式",
        // 带「正在」的话，动作做完十几秒了还写着"正在交接控制权"，读起来像卡住了。
        "takeover" => "交接过控制权",
        "audit" => "正在查审计记录",
        "setInputBlock" => "正在切换输入屏蔽",
        "environment" or "environmentCheck" or "environmentFix" => "正在环境自检",
        null or "" => "空闲",
        _ => "正在执行 " + command,
    };
}
