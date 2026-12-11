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
    // 装到哪就以实际位置为准：从 app\ 里跑，就报 app\ 里的 exe（安装目录是可选的，不能写死）
    public static string CliPath => Path.Combine(AppContext.BaseDirectory, "agentdesk-cli.exe");

    public static string McpPath => Path.Combine(AppContext.BaseDirectory, "agentdesk-mcp.exe");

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
        text.AppendLine("   先跑一次 whoami：它会告诉你现在被认成谁（Trae / Cursor / Claude Code / Codex 这些能自动认）。");
        text.AppendLine("   认不出来才需要署名：--client \"你的产品名\"，或设一次 AGENTDESK_CLIENT。你署什么，控制台顶部就显示什么。");
        text.AppendLine();
        text.AppendLine("2) MCP（Claude Code / Cursor 之类支持 MCP 的客户端）");
        text.AppendLine("   在 MCP 配置里加：");
        text.AppendLine("   { \"mcpServers\": { \"agentdesk\": { \"command\": \"" + Escape(McpPath) + "\" } } }");
        text.AppendLine("   第一条先 agentdesk_who { name: \"你的产品名 · 这次干什么\" } 报名字：控制台顶栏和审计日志按它显示，");
        text.AppendLine("   没报名字时点击 / 输入 / 启动这类动作会被拒（只读命令照常）。之后每条工具也能带 who 临时署名。");
        text.AppendLine("   工具名以 agentdesk_ 开头：who / status / screenshot / windows / uia / uia_click / uia_set /");
        text.AppendLine("   wait_uia / annotated / ocr / find_click / click / drag / move / scroll / type / key /");
        text.AppendLine("   clipboard_read / clipboard_write / push_file / pull_file / launch / shell / ps / kill /");
        text.AppendLine("   job_run / job_list / job_output / job_cancel / display / window / capture_rect / diff /");
        text.AppendLine("   wait / keep_awake / watchdog / takeover / lease / audit / watch。");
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
        text.AppendLine("- 点按钮优先用 uia-click --name \"保存\"（按控件自己的模式点，界面挪了也不会偏），别先猜坐标；");
        text.AppendLine("  只有拿不到控件时才退回 click --x/--y。");
        text.AppendLine("- 点完要确认生效：click 加 --verify，回执会直接告诉你画面动没动；没动别再点第二下，先 capture 看。");
        text.AppendLine("- 等界面别 sleep：wait --uia \"标题\"（等控件）或 wait --window / --stable。条件满足立刻返回。");
        text.AppendLine("- 窗口标题按系统语言可能不一样（中文系统里记事本也可能显示 Notepad）；拿不准先 windows 看一眼准确标题。");
        text.AppendLine("- 不知道按钮叫什么：用 annotated（图上编号 + 带桌面坐标的清单），照着清单里的 x/y 点。");
        text.AppendLine("- 自绘界面（QQ NT、Electron、游戏面板、纯画布）uia 里大多是空的：改用 ocr 认字，");
        text.AppendLine("  或者直接 find --text \"登录\" --click —— 它会先认出这几个字再点这几个字自己的中心，不用你算坐标。");
        text.AppendLine("  菜单一行挤着「文件 编辑 查看」也点不错；回执里的 matched 是真正对上的那几个字，text 是整行。");
        text.AppendLine("- 目标窗口不在前台时 find --click 会拒点（认出的坐标其实属于压着它的窗口）：");
        text.AppendLine("  加 --auto-activate 让它先切过去重认再点；确实要在当前位置硬点才用 --force。");
        text.AppendLine("- 窗口标题会跟着内容变（音乐播放器显示歌名、编辑器显示文件名）时，别用 --window 找，");
        text.AppendLine("  改用 --pid 认进程（windows 里有 pid）；回执里说「近似认到」，说明有一个字认错了，换屏上实际的写法。");
        text.AppendLine("- 每次动手前后都看一眼：动手前用截图或控件树确认位置，动手后用截图对比确认生效，别假设成功。");
        text.AppendLine("- 返回 ok=false 时 message 已经写了原因和下一步，照它说的做；同样的调用别反复重试。");
        text.AppendLine("- 我随时会接手：动手前先 status，看到「人在操作」就停手观察——截图、看窗口、读作业输出都还能用，");
        text.AppendLine("  但别再发点击输入，也别反复重试同一条被拒的命令。我交回时回执会写清我动了多久、开了/关了哪些窗口、");
        text.AppendLine("  改了哪些控件值，照着重新看一眼当前状态再继续，不要拿接手前的画面接着点。");
        text.AppendLine("- 多个 agent 共用这台机器时，动手前 lease 租座位（CLI：lease --ttl 120；MCP：agentdesk_lease），");
        text.AppendLine("  干久了 renew，干完 release；只读命令不用租。只有你一个 agent 时可以不管。");
        text.AppendLine("- 注销会话、退出后台服务、往系统目录写文件、执行脚本默认被拒，确实要做加 --allow-dangerous。");
        text.AppendLine("- 密码、验证码这类内容用 type --secret，正文不会进审计日志。");
        text.AppendLine();
        text.AppendLine("常用命令（命令行写法，MCP 换成同名工具、HTTP 换成同名接口）：");
        text.AppendLine("  status                              会话状态、谁在操作、Host 占用 / Agent 往返 / 上条命令耗时");
        text.AppendLine("  whoami                              这次调用被认成谁、凭什么（名字不对时先看它）");
        text.AppendLine("  ensure --timeout 40                 幂等就绪：Host 在跑、会话在、Agent 已连（第一步就跑它）");
        text.AppendLine("                                      回执说「后台服务没在运行」就停下来，让人在控制台点「启动并连接」");
        text.AppendLine("  capture --out shot.png              截图（--rect \"x,y,w,h\" 只截一块）");
        text.AppendLine("  annotated --window \"记事本\"          标注图：红框编号 + 带桌面坐标的可点控件清单");
        text.AppendLine("  ocr --window \"QQ\" --find \"发送\"      认屏幕上的字：每行文字 + 桌面坐标 + 标注图（UIA 空的自绘界面用）");
        text.AppendLine("  ocr --pid 54756                    标题跟着内容变时（播放器、编辑器）按进程认");
        text.AppendLine("  find --text \"登录\" --click          按界面上的字点这几个字自己的中心，不猜坐标；");
        text.AppendLine("                                      目标不在前台会拒点，要它自动切过去加 --auto-activate");
        text.AppendLine("  windows                             有哪些窗口");
        text.AppendLine("  window --title \"记事本\" --action maximize   切前台/最大化/最小化/还原/关闭/移动（同标题多个时优先前台；要精确给 --handle）");
        text.AppendLine("  uia --window \"记事本\" --depth 5     控件树（定位按钮用这个）");
        text.AppendLine("  uia-click --name \"保存\"             按控件点（--automation-id / --action invoke|toggle|expand）");
        text.AppendLine("  click --x 100 --y 200 --verify      点击并核对画面有没有变（--clicks 2 双击，--button right 右键）");
        text.AppendLine("  drag --from \"10,20\" --to \"300,400\"   拖拽");
        text.AppendLine("  type --text \"你好\"                   输入文字（中文/emoji 走 Unicode，不受输入法影响）");
        text.AppendLine("  key --keys \"Ctrl+S\"                 组合键");
        text.AppendLine("  shell --path notepad.exe --wait     起程序并等它退出");
        text.AppendLine("  wait --uia \"新建\" --timeout 10       等控件出现（--gone 等消失）");
        text.AppendLine("  wait --window \"记事本\" --timeout 10  等窗口出现，别用 sleep");
        text.AppendLine("  push --from 本机.png                把文件放进子会话；pull --from 子会话.png 取回本机");
        text.AppendLine("  diff --since 基准.png                 和基准图比，确认画面变了没有");
        text.AppendLine("  keep-awake --for 600                跑长任务时别让子会话睡过去（--off 关）");
        text.AppendLine("  record --out task.json / replay --in task.json   录一串命令再重放");
        text.AppendLine("  takeover --for 120 --reason \"我来\"    把控制权交给人工（人直接在画面上动手也会自动接管）");
        text.AppendLine("  takeover --release                  确认人走开了，把控制权拿回来（回执写明他动了什么）");
        text.AppendLine("  takeover report [--id xxx]          看过去几次人工接管：时长、窗口增删、控件改动");
        text.AppendLine("  lease --ttl 120 / --renew / --release / --status   座位租约，多个 agent 抢同一台机器时用");
        text.AppendLine("  audit --tail 20                     最近谁做了什么");

        return text.ToString();
    }

    private static string Escape(string path) => path.Replace("\\", "\\\\");
}
