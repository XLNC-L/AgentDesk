using System.Text;

namespace AgentDesk.Core.Contract;

/// <summary>
/// 给外部 AI 的一段接入说明。控制台的"复制提示词"、<c>agentdesk-cli prompt</c> 和文档共用这一份。
/// <para>
/// 只留"不照做就会出错"的内容：怎么接进来、坐标怎么算、动手的规矩。
/// 以前这份有 150 多行，贴在对话里比代码还长，AI 反而不读。
/// 细节一律指向 <c>--help</c> 和 HTTP 根路径。
/// </para>
/// </summary>
public static class PromptText
{
    // 装到哪就以实际位置为准：从 app\ 里跑，就报 app\ 里的 exe（安装目录是可选的，不能写死）
    public static string CliPath => Path.Combine(AppContext.BaseDirectory, "agentdesk-cli.exe");

    /// <summary>
    /// MCP 的 exe 位置。原则只有一条：程序在哪，就从哪找，绝不写死某个开发目录。
    /// 安装版把 agentdesk-mcp.exe 和 AgentDesk.exe 放在同一个 app\ 目录，第一项就命中；
    /// 开发态桌面端在 src\AgentDesk.Desktop\bin\...，MCP 在 artifacts\bin\...，才需要逐级向上找。
    /// </summary>
    public static string McpPath
    {
        get
        {
            var beside = Path.Combine(AppContext.BaseDirectory, "agentdesk-mcp.exe");
            if (File.Exists(beside))
            {
                return beside;
            }

            // 有的布局会把 MCP 单独收进子目录
            var nested = Path.Combine(AppContext.BaseDirectory, "mcp", "agentdesk-mcp.exe");
            if (File.Exists(nested))
            {
                return nested;
            }

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
            {
                var candidates = new[]
                {
                    Path.Combine(dir.FullName, "app", "agentdesk-mcp.exe"),
                    Path.Combine(dir.FullName, "agentdesk-mcp.exe"),
                    Path.Combine(dir.FullName, "artifacts", "bin", "AgentDesk.Mcp", "release_win-x64", "agentdesk-mcp.exe"),
                    Path.Combine(dir.FullName, "src", "AgentDesk.Mcp", "bin", "Release", "net8.0-windows", "agentdesk-mcp.exe"),
                    Path.Combine(dir.FullName, "src", "AgentDesk.Mcp", "bin", "Release", "net8.0", "agentdesk-mcp.exe"),
                };

                foreach (var candidate in candidates)
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            // 一个都没找到：返回旁边的路径，由调用方提示"先安装/构建 MCP"，而不是伪装成可用。
            return beside;
        }
    }

    /// <summary>MCP 配置片段。路径跟着程序位置走；找不到就直说，不给一条坏路径。</summary>
    private static string McpConfigLine()
    {
        var path = McpPath;
        return File.Exists(path)
            ? "{ \"mcpServers\": { \"agentdesk\": { \"command\": \"" + Escape(path) + "\" } } }"
            : "未找到 agentdesk-mcp.exe（先运行安装程序或构建 MCP），装好后再点一次复制";
    }

    /// <summary>完整的接入提示词。给了 HTTP 端点就一并写上。</summary>
    public static string Build(HttpEndpoint? http = null)
    {
        var text = new StringBuilder();
        text.AppendLine("我这台 Windows 上跑着 AgentDesk：它在系统里开了一个独立子会话（第二张桌面）。");
        text.AppendLine("你在里面操作程序，我这边的前台焦点不会被抢走，我随时能切过去接管。");
        text.AppendLine();
        text.AppendLine("三种接入方式，任选一种：");
        text.AppendLine();
        text.AppendLine("1) 命令行（最省事）：" + CliPath);
        text.AppendLine("2) MCP：" + McpConfigLine());
        text.AppendLine("   第一次先调 agentdesk_who 报名字，否则点击/输入/启动会被拒。");
        text.AppendLine("3) HTTP：" + (http is not null
            ? http.BaseUrl + "/api/<命令>?token=" + http.Token + "（先 GET 根路径看命令清单）"
            : @"控制台启动后台服务后，地址在 %LOCALAPPDATA%\AgentDesk\http.endpoint 里"));
        text.AppendLine();
        text.AppendLine("署名：先跑 whoami，能自动认出 Trae / Cursor / Claude Code / Codex；");
        text.AppendLine("认不出就用 --client \"你的产品名\"（或设一次 AGENTDESK_CLIENT）。你署什么，控制台顶部就显示什么。");
        text.AppendLine();
        text.AppendLine("动手前必做：");
        text.AppendLine("- 先 ensure --timeout 40：确认 Host 在跑、会话在、Agent 已连。");
        text.AppendLine("  回执说「后台服务没在运行」就停下来，请人在控制台点「启动并连接」，不要自己硬试。");
        text.AppendLine("- 先 status：看到「人在操作」就停手，只读命令（截图、看窗口、读作业输出）还能用。");
        text.AppendLine();
        text.AppendLine("操作规矩：");
        text.AppendLine("- 坐标是子会话桌面的像素，左上角 (0,0)。截图默认缩到 1280 宽，回执里有缩放比，");
        text.AppendLine("  图上的点要乘回去才是真坐标；要原尺寸就把宽度设 0。");
        text.AppendLine("- 点按钮优先 uia-click --name \"保存\"（按控件点，界面挪了也不偏），拿不到控件才退回 click --x/--y。");
        text.AppendLine("- 点完加 --verify 确认生效；画面没动就 capture 看一眼，别原样再点第二下。");
        text.AppendLine("- 等界面用 wait --uia / --window / --stable，不要 sleep。");
        text.AppendLine("- 自绘界面（QQ NT、Electron、游戏面板）UIA 里是空的：用 ocr 认字，");
        text.AppendLine("  或 find --text \"登录\" --click —— 它先认出这几个字，再点这几个字自己的中心。");
        text.AppendLine("- 目标窗口不在前台时 find --click 会拒点，加 --auto-activate 让它先切过去重认；");
        text.AppendLine("  窗口标题会随内容变（播放器、编辑器）时用 --pid 而不是 --window。");
        text.AppendLine("- 多个 agent 共用这台机器时先 lease --ttl 120，干久了 renew，干完 release；只读命令不用租。");
        text.AppendLine("- 任务完成后保存结果，确认无人接管、没有其他人使用或未完成作业，主动用 agentdesk_logoff {allowDangerous:true} 或 logoff --allow-dangerous 注销本次唤起的分身。用户要求保留时除外。");
        text.AppendLine("- 注销会话、退出后台服务、执行脚本默认被拒，确实要做加 --allow-dangerous。");
        text.AppendLine("- 密码、验证码用 type --secret，正文不会进审计日志。");
        text.AppendLine("- 返回 ok=false 时 message 已写清原因和下一步，照着做，别反复重试同一条。");
        text.AppendLine();
        text.AppendLine("常用命令：status  whoami  ensure  capture  annotated  ocr  find  windows  uia  uia-click");
        text.AppendLine("          click  type  key  wait  push  pull  diff  takeover  lease  audit");
        text.AppendLine("完整参数：agentdesk-cli --help，或 GET HTTP 根路径看命令清单。");

        return text.ToString();
    }

    private static string Escape(string path) => path.Replace("\\", "\\\\");
}