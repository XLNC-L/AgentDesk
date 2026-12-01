using System.Text;

namespace AgentDesk.Core.Contract;

/// <summary>
/// 给外部 AI 的一段接入说明。控制台的"复制提示词"、<c>agentdesk-cli prompt</c> 和文档共用这一份，
/// 免得三处各写一套、改一处忘两处。
/// <para>
/// 内容只留"必须知道"的：三种调用方式、坐标怎么算、动手的规矩。写太长 AI 反而不读。
/// </para>
/// </summary>
public static class PromptText
{
    public static string CliPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk", "bin", "agentdesk-cli.exe");

    public static string McpPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentDesk", "bin", "agentdesk-mcp.exe");

    /// <summary>完整的接入提示词。给了 HTTP 端点就一并写上。</summary>
    public static string Build(HttpEndpoint? http = null)
    {
        var text = new StringBuilder();
        text.AppendLine("我这台 Windows 上跑着 AgentDesk：它在系统里开了一个独立的子会话（相当于第二张桌面），");
        text.AppendLine("你可以在里面操作程序，而我这边的前台焦点不会被抢走，我随时能切过去接管。");
        text.AppendLine();
        text.AppendLine("三种调用方式，任选一种：");
        text.AppendLine();
        text.AppendLine("1) 命令行（最省事，任何能执行命令的 agent 都能用）");
        text.AppendLine("   " + CliPath);
        text.AppendLine("   先跑一次 status 看会话在不在；动手指令必须报名字，用 --client \"你的名字\" 或环境变量 AGENTDESK_CLIENT。");
        text.AppendLine();
        text.AppendLine("2) MCP（Claude Code / Cursor 之类支持 MCP 的客户端）");
        text.AppendLine("   在 MCP 配置里加：");
        text.AppendLine("   { \"mcpServers\": { \"agentdesk\": { \"command\": \"" + Escape(McpPath) + "\" } } }");
        text.AppendLine("   工具名以 agentdesk_ 开头：status / screenshot / windows / uia / click / drag / move /");
        text.AppendLine("   scroll / type / key / clipboard_read / clipboard_write / push_file / launch / wait /");
        text.AppendLine("   diff / takeover / audit / watch。");
        text.AppendLine();

        if (http is not null)
        {
            text.AppendLine("3) HTTP（curl、Python、网页 fetch）");
            text.AppendLine("   " + http.BaseUrl + "/api/<命令>?token=" + http.Token);
            text.AppendLine("   先 GET " + http.BaseUrl + "/ 看命令清单和参数；POST 的 body 就是参数 JSON。");
            text.AppendLine("   署名用请求头 X-AgentDesk-Client: 你的名字。");
            text.AppendLine();
        }
        else
        {
            text.AppendLine("3) HTTP：控制台把后台服务跑起来之后，地址在 %LOCALAPPDATA%\\AgentDesk\\http.endpoint 里；");
            text.AppendLine("   GET 那个地址的根路径能看到命令清单。");
            text.AppendLine();
        }

        text.AppendLine("操作规矩（这些不是建议，是不照做就会出错的）：");
        text.AppendLine("- 坐标是子会话桌面的像素，左上角 (0,0)。截图默认缩到 1280 宽返回，图上的点要乘回缩放比才是真坐标；");
        text.AppendLine("  回执里直接写了缩放比和桌面尺寸，按它算，别自己猜。要原尺寸图就把宽度设 0。");
        text.AppendLine("- 每次动手前后都看一眼：动手前用截图或控件树确认位置，动手后用截图对比确认生效，别假设成功。");
        text.AppendLine("- 找按钮优先用控件树（uia）拿矩形，比在图上目测稳；拿不到再退回看图。");
        text.AppendLine("- 返回 ok=false 时 message 已经写了原因和下一步，照它说的做；同样的调用别反复重试。");
        text.AppendLine("- 我接管期间你的输入会被拒，回执里有剩余秒数；要立刻拿回控制权就调 takeover --release。");
        text.AppendLine("- 注销会话、退出后台服务、往系统目录写文件、执行脚本默认被拒，确实要做加 --allow-dangerous。");
        text.AppendLine();
        text.AppendLine("常用命令（命令行写法，MCP 换成同名工具、HTTP 换成同名接口）：");
        text.AppendLine("  status                              会话状态、谁在操作");
        text.AppendLine("  capture --out shot.png              截图");
        text.AppendLine("  windows                             有哪些窗口");
        text.AppendLine("  uia --window \"记事本\" --depth 5     控件树（定位按钮用这个）");
        text.AppendLine("  click --x 100 --y 200               点击（--clicks 2 双击，--button right 右键）");
        text.AppendLine("  drag --from \"10,20\" --to \"300,400\"   拖拽");
        text.AppendLine("  type --text \"你好\"                   输入文字");
        text.AppendLine("  key --keys \"Ctrl+S\"                 组合键");
        text.AppendLine("  shell --path notepad.exe --wait     起程序并等它退出");
        text.AppendLine("  wait --window \"记事本\" --timeout 10  等窗口出现，别用 sleep");
        text.AppendLine("  diff --since 基准.png                 和基准图比，确认画面变了没有");
        text.AppendLine("  takeover --for 120 --reason \"我来\"    把控制权交给人工");
        text.AppendLine("  audit --tail 20                     最近谁做了什么");

        return text.ToString();
    }

    private static string Escape(string path) => path.Replace("\\", "\\\\");
}
