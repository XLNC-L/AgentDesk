# MCP 服务

`agentdesk-mcp.exe` 是个 stdio 的 MCP 服务器，把 AgentDesk 的动作包成工具。Claude Code、Cursor、Claude Desktop 之类支持 MCP 的客户端都能接。

当 Host 不在运行时，MCP 会尝试通过已有控制台或已注册的登录任务唤起后台服务。查询状态不会创建分身。若状态为 Idle 且 childSessionId 大于 0，表示 Host 恢复了原分身的记录，可以继续使用或主动注销。

## 安装

使用 [Windows 安装器](https://github.com/XLNC-L/AgentDesk/releases/latest) 时，MCP 服务端位于安装目录的 `app` 文件夹。升级后重新连接客户端，刷新工具列表。若使用源码仓库的 `tools/install-cli.ps1` 单独安装，程序位于 `%LOCALAPPDATA%\AgentDesk\bin`。

## 配

客户端配置里加一段：

```json
{
  "mcpServers": {
    "agentdesk": {
      "command": "C:\\Users\\<你>\\AppData\\Local\\AgentDesk\\app\\agentdesk-mcp.exe"
    }
  }
}
```

控制台「设置 → AI 接入 → 复制 MCP 配置」能直接把这个片段复制出来，路径已经填好。

想让它以特定名字出现在控制台顶部，给这个 server 加环境变量：

```json
"agentdesk": {
  "command": "…\\agentdesk-mcp.exe",
  "env": { "AGENTDESK_CLIENT": "Claude Code" }
}
```

未配置名字时会尝试自动识别。也可以用 `agentdesk_who` 署名。

## 工具

v0.1.10 提供 40 个工具。后台待命时先查询状态，截图或列窗口会唤起分身。任务完成后先保存结果，确认没有人接管、其他使用者或未完成作业，再调用 `agentdesk_logoff`，参数为 `{"allowDangerous":true}`。注销会关闭分身程序，保留 Host。用户要求保留分身时请勿注销。

| 工具 | 干什么 |
| --- | --- |
| `agentdesk_status` | 只查询状态，不唤起分身 |
| `agentdesk_logoff` | 注销分身并保留后台服务，确认注销后自动关闭画中画。需要显式传入 `allowDangerous: true` |
| `agentdesk_screenshot` | 截图，回路径和尺寸（默认缩到 1280 宽） |
| `agentdesk_windows` | 顶层窗口清单 |
| `agentdesk_uia` | 控件树：类型、名字、矩形、可用动作 |
| `agentdesk_click` | 点击（`clicks:2` 双击，`button:"right"` 右键） |
| `agentdesk_drag` | 按住拖过去，分步移动 |
| `agentdesk_move` | 移动指针 |
| `agentdesk_scroll` | 滚轮 |
| `agentdesk_type` | 输入文字 |
| `agentdesk_key` | 组合键，例如 `Ctrl+S` |
| `agentdesk_clipboard_read` / `agentdesk_clipboard_write` | 读 / 写剪贴板 |
| `agentdesk_push_file` | 把本机文件放进子会话能访问的位置 |
| `agentdesk_launch` | 起程序，`waitMs>0` 时等退出并回退出码与输出 |
| `agentdesk_ps` | 列子会话里的进程（pid、会话号、窗口标题、内存、是否受保护） |
| `agentdesk_kill` | 按 pid / 名字结束进程，支持 `tree`、白名单拒绝 |
| `agentdesk_wait` | 等窗口出现 / 消失 / 状态变化 / 画面稳定 |
| `agentdesk_diff` | 与基准图比，确认操作到底生效没有 |
| `agentdesk_takeover` | 把控制权交给人工 N 秒（`seconds` / `reason`），或立刻交回（`release:true`）；`action:"report"` + `id` 查历史接管记录 |
| `agentdesk_audit` | 最近谁做了什么 |
| `agentdesk_watch` | 开关观看模式 |
| `agentdesk_uia_click` | 按控件（而不是坐标）点，适合菜单项和按钮 |
| `agentdesk_uia_set` | 往控件写值 / 拖范围 / 展开折叠 / 勾选 / 滚入视野 |
| `agentdesk_job_run` | 命令丢后台跑，立刻返回作业号 |
| `agentdesk_job_list` | 列作业：状态、pid、输出量、命令行 |
| `agentdesk_job_output` | 按游标增量取作业输出 |
| `agentdesk_job_cancel` | 收掉作业，连子进程一起 |
| `agentdesk_display` | 读子会话分辨率、色深、刷新率、缩放 |
| `agentdesk_wait_uia` | 等某个控件出现 / 消失 / 变可用 |
| `agentdesk_pull_file` | 把子会话里的文件取到本机 |
| `agentdesk_window` | 单个窗口的操作：移动、缩放、置顶、关闭 |
| `agentdesk_keep_awake` | 临时请求保持唤醒，系统锁屏策略仍可能生效 |
| `agentdesk_watchdog` | 看门狗：会话掉了自动拉回来 |
| `agentdesk_annotated` | 在截图上标出控件编号，方便回话里指位置 |
| `agentdesk_capture_rect` | 只截指定区域 |
| `agentdesk_ocr` | 截图后做文字识别，回文本和坐标 |
| `agentdesk_find_click` | 按画面上的文字找目标再点 |

## 它在协议里怎么自我介绍

`initialize` 会返回一段 `instructions`，客户端通常会把它塞进模型上下文：

> 这台机器上有一个 Windows 子会话（「桌面分身」），agent 在里面操作不会抢走人的前台焦点。所有坐标都是子会话桌面的像素，左上角 (0,0)。先 agentdesk_screenshot 或 agentdesk_windows 看清楚再动手；截图默认缩到 1280 宽，图上的点要乘 (desktopWidth / width) 才是真坐标，回执里写了实际缩放。动完手用 agentdesk_screenshot 或 agentdesk_uia 确认结果，别假设成功。返回 ok=false 时 message 已经写明原因和下一步，照它说的做，别反复重试同一条。**人随时会接手**：动手前先 agentdesk_status，看到「人在操作」就停手观察，人交回后照回执里的摘要重看一眼当前状态再继续。**多个 agent 共用这台机器时**，动手前用 agentdesk_lease 租座位，干久了 renew，干完 release；只读命令不用租。

人正在操作时，工具回执最前面会多一行：

```
⏸ 人正在操作画面（还剩 21 秒自动交回，接管 20261205-131502）。先观察，别发点击/输入；交回后回执会写清他改了什么。
```


## 排查

日志在 `%LOCALAPPDATA%\AgentDesk\logs\mcp.log`（stdout 只走协议，诊断一律写这里）。

服务本身不存状态，所有动作都转给后台服务；后台服务没起来时工具会回：

```
后台服务没在运行。让用户在 AgentDesk 控制台点「启动并连接」。
```
