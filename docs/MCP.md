# MCP 服务

`agentdesk-mcp.exe` 是个 stdio 的 MCP 服务器，把 AgentDesk 的动作包成工具。Claude Code、Cursor、Claude Desktop 之类支持 MCP 的客户端都能接。

## 装

```powershell
.\tools\install-cli.ps1
```

顺手会装到 `%LOCALAPPDATA%\AgentDesk\bin\agentdesk-mcp.exe`（和命令行工具同一个目录）。

## 配

客户端配置里加一段：

```json
{
  "mcpServers": {
    "agentdesk": {
      "command": "C:\\Users\\<你>\\AppData\\Local\\AgentDesk\\bin\\agentdesk-mcp.exe"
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

不设就用「MCP 客户端」。

## 工具

19 个，名字都以 `agentdesk_` 开头。

| 工具 | 干什么 |
| --- | --- |
| `agentdesk_status` | 会话在不在、谁在操作、控制权归谁、有没有排队 |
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
| `agentdesk_wait` | 等窗口出现 / 消失 / 状态变化 / 画面稳定 |
| `agentdesk_diff` | 与基准图比，确认操作到底生效没有 |
| `agentdesk_takeover` | 把控制权交给人工 N 秒，或立刻交回 |
| `agentdesk_audit` | 最近谁做了什么 |
| `agentdesk_watch` | 开关观看模式 |

## 它在协议里怎么自我介绍

`initialize` 会返回一段 `instructions`，客户端通常会把它塞进模型上下文：

> 这台机器上有一个 Windows 子会话（「桌面分身」），agent 在里面操作不会抢走人的前台焦点。所有坐标都是子会话桌面的像素，左上角 (0,0)。先 agentdesk_screenshot 或 agentdesk_windows 看清楚再动手；截图默认缩到 1280 宽，图上的点要乘 (desktopWidth / width) 才是真坐标，回执里写了实际缩放。动完手用 agentdesk_screenshot 或 agentdesk_uia 确认结果，别假设成功。返回 ok=false 时 message 已经写明原因和下一步，照它说的做，别反复重试同一条。

## 排查

日志在 `%LOCALAPPDATA%\AgentDesk\logs\mcp.log`（stdout 只走协议，诊断一律写这里）。

服务本身不存状态，所有动作都转给后台服务；后台服务没起来时工具会回：

```
后台服务没在运行。让用户在 AgentDesk 控制台点「启动并连接」。
```
