<p align="center">
  <img src="docs/images/logo.png" width="96" alt="AgentDesk">
</p>

<h1 align="center">AgentDesk</h1>

<p align="center">
  <b>给 AI 一个单独的 Windows 桌面：它在那里点鼠标、打字、看屏幕，你的桌面照常干活。</b><br>
  登录后在托盘待命，AI 开始操作时显示画中画，注销分身后继续待命。
</p>

<p align="center">
  <a href="https://github.com/XLNC-L/AgentDesk/releases/latest"><img src="https://img.shields.io/badge/Download-v0.1.11-2ea44f?style=for-the-badge" alt="Download"></a>
  <a href="https://github.com/XLNC-L/AgentDesk/releases/latest"><img src="https://img.shields.io/badge/Windows-10%2F11%20Pro-0078D4?style=for-the-badge&logo=windows11&logoColor=white" alt="Windows"></a>
  <img src="https://img.shields.io/badge/.NET-8-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 8">
  <img src="https://img.shields.io/badge/License-MIT-yellow?style=for-the-badge" alt="MIT">
</p>

<p align="center">
  <a href="#下载">下载</a> ·
  <a href="#使用">使用</a> ·
  <a href="docs/architecture.md">架构</a> ·
  <a href="docs/CLI.md">命令行</a> ·
  <a href="docs/MCP.md">MCP</a> ·
  <a href="docs/limitations.md">已知限制</a>
</p>

<p align="center">
  <img src="docs/images/console.png" width="860" alt="AgentDesk 控制台：子会话桌面就嵌在窗口里">
</p>

<p align="center"><sub>控制台窗口：agent 的桌面就嵌在中间那块画面里。你看着它干活，看到不对就直接在画面上动手——输入自动转到你手上、agent 就地暂停观察；停手若干秒自动交回（默认 25 秒，设置里可改 5~600），交回时它会收到「你动了多久、开了什么窗口、改了哪些控件」。画面里那颗小圈标着 agent 此刻在点哪儿，松手 1.4 秒后淡成常驻淡影留在原位，配色跟着底下的画面自动换。</sub></p>

## 下载

**[下载 AgentDesk 0.1.11 安装器（Windows x64）](https://github.com/XLNC-L/AgentDesk/releases/download/v0.1.11/AgentDesk-0.1.11-setup.exe)** · [发布说明和 SHA-256](https://github.com/XLNC-L/AgentDesk/releases/tag/v0.1.11) · [更新日志](CHANGELOG.md)

- 支持 Windows 10 / 11 专业版、企业版或教育版。家庭版缺少 Windows 子会话功能。
- 安装器自带 .NET 运行时。默认安装到当前用户的 `%LOCALAPPDATA%\AgentDesk`，安装时无需提权。创建分身需要管理员权限。
- 升级前先保存分身里的工作、注销分身并退出 AgentDesk。升级后重新连接 MCP 客户端，以加载新的注销工具。使用旧版规则文件的用户可在设置中更新 AgentDesk 段落。
- 安装包未签名，Windows 可能显示未知发布者提示。请核对下载来源和发布页的 SHA-256。

## 0.1.11 有什么变化

这一版集中修"分身起不来"和"明明已经有权限，却还要人去点一下"这两类问题。

| 现场 | 原因 | 现在 |
| --- | --- | --- |
| 点启动后直接变成失败，日志报 `Value does not fall within the expected range` 或 `0x80070002` | 后台 Host 连子会话时完全没带账号密码，控件停在没人看得见的登录界面，20 秒后判定会话没起来，再去拉 Agent 必然失败 | Host 自己从设置里解出保存的密码，预填用户名后送进控件，直接进桌面 |
| 分身永远建不出来，事件日志里 `会话 N 断开，原因代码 12` | 系统被设成"每用户只允许一个会话"（`fSingleSessionPerUser=1`），同账号第二个会话被秒断 | 启动前检查并纠正这个值 |
| 后台常驻时打开控制台，画面一直停在"正在连接" | Host 占着会话，一个子会话同时只接受一个 RDP 客户端，控制台再连只会拿到"内部错误"并无限重试 | 控制台连之前请 Host 让出画面，会话转 Disconnected 后接管。实测 2 秒完成，AI 抓图不受影响 |
| 勾上「永久管理员权限」点保存，勾又变回没勾 | 和后台常驻冲突时代码静默把勾抹掉，不给任何提示 | 明确问一句二选一；当前没有管理员权限时自己弹 UAC 提权重启，新进程回来补建任务 |
| 没开控制台时，AI 一调用就报"要先点启动并连接" | 命令行只会报错，不会自救 | 自己借已注册的登录任务静默拉起（不弹 UAC），从零到就绪 11~14 秒 |

另外清理了历史遗留的 14 个 `AgentDesk-Launch-*` 计划任务。

## 0.1.10 有什么变化

后台 Host 可以独立建会话。即使没有打开控制台，第一条截图或窗口查询也能唤起分身。控制台收在托盘时，AI 唤起分身会自动显示置顶画中画。每次会话只自动显示一次，手动收起后不会反复弹出。打开主窗口时可以直接查看画面。收进托盘时仍有后台运行提示，AI 操作期间不再重复通知。

| 操作 | 结果 |
| --- | --- |
| 登录后待命、单击托盘图标、查询状态 | 不创建分身 |
| AI 首次截图、列窗口或请求启动 | Host 建立分身并启动 Agent |
| 用户打开已有分身的控制台 | 可以看画面和接管操作 |
| AI 或用户注销分身 | 关闭分身及其程序，收起画中画，保留后台服务 |
| 在托盘菜单选择退出 | 注销分身并关闭后台服务和控制台 |

> 分身使用你的 Windows 账户，可以访问同一账户下的文件和网络。请只接入可信的客户端。某些单实例应用可能随分身登录而切换会话。注销时，AgentDesk 会尝试恢复原本在主桌面运行、且在分身中出现过的 EarTrumpet 和 TranslucentTB。

## 为什么需要它

在同一个桌面上，AI 点击窗口或输入文字时，可能会和你争用鼠标或键盘焦点。AgentDesk 给 AI 创建一个**独立的 Windows 子会话**（child session）。AI 在分身里用 `SendInput` 操作自己的鼠标和键盘，你可以继续使用主桌面。两个会话仍共享同一个用户账户，单实例应用可能受分身登录影响。

主流"后台自动化"方案都有硬伤：

| 路线 | 代表 | 限制 |
| --- | --- | --- |
| 隐藏 Win32 桌面（`CreateDesktop`） | lowlevel-computer-use-mcp | 拖拽、全局快捷键、游戏类真实输入基本不可用 |
| 留在原桌面 + UIA/窗口消息 | layershot、winapp-cli | 发不了 Ctrl/Alt 组合键，WinUI 新应用点不准 |
| 虚拟机会话 | Hyper-V / Sandbox | 成本高，跨越了"本机"边界 |
| **独立 Windows 会话** | **AgentDesk** | 需专业版以上；每用户同时只能一个子会话 |

## 架构

```
┌──────────────────────── 主会话 (console) ────────────────────────┐
│  AgentDesk.exe   WPF 控制台（asInvoker，窗口内提权，Fluent 2）     │
│    └ WindowsFormsHost + MsRdpClient10：子会话画面真嵌进窗口布局     │
│        │  环回 TCP + 令牌 JSON（IPC）                             │
│  AgentDesk.Host  提权常驻：开子会话 / 拉起 / 屏蔽输入 / 注销        │
└───────────────────────────────────────────────────────────────────┘
                              │ 环回 RDP（ConnectToChildSession）
┌──────────────────────── 子会话 ───────────────────────────────────┐
│  AgentDesk.Agent  无界面 daemon：采集 / 注入 / UIA / 心跳          │
│  目标程序（被 agent 操作的那个）                                   │
└───────────────────────────────────────────────────────────────────┘
```

分层原则：

- **权限先讲清楚**：清单写的是 `asInvoker`，程序能以普通权限起来、主窗口先出来；只有在没有管理员令牌时才在窗口内弹一层提示——为什么要管理员、不给会怎样——用户点「以管理员身份启动」才 `runas` 自己；提权后的新进程接管界面，没权限的那份退出。`AgentDesk.Host` 由提权后的控制台直接拉起，继承管理员令牌，全程只弹这一次 UAC。
- **agent 在会话内**：注入和采集都由会话内的 daemon 执行，主端不模拟输入。
- **前台连接和后台预览**  控制台直接连接时，RDP 控件负责解码和显示。后台模式下由 Host 维持连接，画中画定期从分身抓取画面。
- **控制台必须是 WPF**：WinUI 3 的合成层会把子 HWND 盖黑（见 `docs/adr/0003`），而 WPF 的 `WindowsFormsHost` 能让 ActiveX 控件跟着布局一起动、一起裁——画面是真的嵌在窗口里，不是另开一扇窗贴上去。

## 目录

```
src/
  AgentDesk.Core/    契约、状态机模型、约束校验（无平台依赖）
  AgentDesk.Session/ 子会话 API、计划任务拉起器、RDP 宿主、会话控制器
  AgentDesk.Host/    提权常驻进程（IPC 服务端）
  AgentDesk.Agent/   子会话内 daemon
  AgentDesk.Desktop/ WPF 控制台：内嵌 RDP 画面、设置抽屉、环境自检
  AgentDesk.Mcp/     通过标准输入输出为 AI 客户端提供 MCP 工具
  AgentDesk.Cli/     命令行入口 agentdesk-cli：给外部 agent 用的点击/输入/截屏
docs/                架构、限制、ADR
```

## 构建

要求：

- Windows 10 1809 及以上 / Windows 11，**专业版或更高**（家庭版无法承载子会话）
- .NET SDK 8.0+
- 跑 `tools/` 下的验收脚本（`nightly-acceptance.ps1`）需要 **PowerShell 7+**，脚本头部带 `#Requires -Version 7.0`，5.1 会直接报错退出

```powershell
dotnet build AgentDesk.sln -c Release
```

控制台本身**不**在清单里强要管理员（`asInvoker`）：双击后主窗口直接出来，有管理员令牌就是正常界面，什么都不弹；没有令牌时窗口内才弹一层权限提示，讲清为什么要管理员、不给会怎样，点「以管理员身份启动」才 `runas` 自己，在 UAC 上点「否」就留在界面里并说明结果。为什么要管理员：建子会话、把 RDP 控件跨会话嵌进窗口，这些都由系统按令牌校验，普通权限一律被拒。提权之后 `AgentDesk.Host` 由控制台直接继承管理员令牌拉起，不再弹第二次 UAC。

## 使用

**按需启动**  在控制台的设置中勾选「后台常驻 → 登录时自动在后台启动」。下次登录时，计划任务会启动托盘控制台和后台 Host，等到需要操作桌面时再建会话。想直接使用，也可以在主窗口点「启动并连接」。

**接入 AI**  在「设置 → AI 接入」复制 MCP 配置，添加到客户端并重新连接。默认安装的服务端位于 `%LOCALAPPDATA%\AgentDesk\app\agentdesk-mcp.exe`。详见 [MCP 配置与工具](docs/MCP.md)。

| 任务阶段 | MCP 工具 | 命令行 |
| --- | --- | --- |
| 查看状态 | `agentdesk_status` | `agentdesk-cli status` |
| 唤起并查看桌面 | `agentdesk_screenshot` | `agentdesk-cli capture --out shot.jpg` |
| 完成后注销 | `agentdesk_logoff`，传入 `{"allowDangerous":true}` | `agentdesk-cli logoff --allow-dangerous` |

**结束任务**  MCP 指引会要求 AI 保存结果，确认没有人工接管、其他使用者或未完成作业后，主动注销本次唤起的分身。是否调用取决于客户端。程序不会按空闲时长自动注销。如果 AI 没有执行，可以直接要求它「注销分身，保留后台服务」，或在控制台点「注销会话」。注销会关闭分身里的所有程序，未保存的内容可能丢失。

**登录与锁屏**  Windows 可能要求输入登录密码。首次使用建议先在控制台验证能否登录。控制台可选存储子会话密码，使用 Windows DPAPI 加密后保存在本机。后台 Host 独立连接依赖 Windows 登录环境。AgentDesk 已移除周期性模拟鼠标移动，系统空闲锁屏策略仍可能生效。

## 让外部 agent 用：agentdesk-cli

控制台是给人看的；外部 agent（Claude Code、Codex、自己的脚本）要动手，走命令行：

```powershell
agentdesk-cli status                                  # 会话在不在、Agent 通不通
agentdesk-cli capture --out shot.jpg                  # 抓一张子会话画面，默认缩到 1280 宽
agentdesk-cli click --x 800 --y 520                   # 在子会话里点一下
agentdesk-cli type --text "hello"                     # 输入文本
agentdesk-cli key --keys "Ctrl+S"                     # 组合键
agentdesk-cli windows                                 # 列子会话的顶层窗口
agentdesk-cli uia --window "Notepad"                  # 摊开控件树：类型、名字、坐标、能做什么
agentdesk-cli uia-set --name "用户名" --value "admin"  # 直接往控件里写值，不点坐标也不打字
agentdesk-cli shell --path notepad.exe                # 在子会话里起程序
agentdesk-cli ps                                      # 子会话里都有什么在跑
agentdesk-cli kill --name notepad                     # 结束一个；同名多个只杀内存最大的，--all 才全清
agentdesk-cli job run --path cmd.exe --args "/c dir /s"  # 后台跑长任务，立刻回作业号，不堵后面的命令
agentdesk-cli job output --id 1 --offset 4096         # 接着上次的位置增量取输出
agentdesk-cli job cancel --id 1                       # 连同子进程一起收
agentdesk-cli display                                 # 画面多大、什么刷新率、缩放多少
```

坐标是子会话桌面的像素坐标，左上角为 0,0：先 `capture` 抓一张，量好位置再点。

**谁在操作**：每个调用方都应该自报家门，控制台顶部那行会显示它：

```powershell
agentdesk-cli click --x 800 --y 520 --client "Claude Code"
# 或者设一次环境变量，后面不用每条都带
$env:AGENTDESK_CLIENT = "Claude Code"
```

认不出来时**动手的命令不执行**（退出码 4），并提示怎么署名——不做"随手编个名字"这种事。`--anonymous` 可以明确不署名，控制台显示"匿名调用方"。`agentdesk-cli whoami` 看这次被认成谁、凭什么。

控制台轮询和画中画抓帧不会覆盖外部调用方的操作记录。

`--json` 把 Host 的原始响应透出来，适合脚本解析；退出码 0 成功、1 失败、2 用法错误、3 后台服务没运行。

装到 PATH：`.\tools\install-cli.ps1`（打成单文件扔进 `%LOCALAPPDATA%\AgentDesk\bin`，只改当前用户的 PATH）。完整参数见 [docs/CLI.md](docs/CLI.md)，给外部 agent 直接用的技能描述在 [docs/agent-skills/claude-code/SKILL.md](docs/agent-skills/claude-code/SKILL.md)，复制到 `~/.claude/skills/agentdesk/` 即可。

<details>
<summary>展开早期版本的开发和实测记录（部分行为已变更）</summary>

### P0 实测记录（本机 Windows 11 26H2 build 26300）

一次完整启动的日志顺序：

```
状态 -> Enabling → 子会话能力已开启
状态 -> Connecting → 属性 OK：SecuredSettings2 / AdvancedSettings / ConnectToChildSession
状态 -> WaitingForSession → 子会话 id = 15
状态 -> Ready → 会话 15 已完成登录（出现 explorer）
状态 -> Launching → 已请求在会话 15 启动 AgentDesk.Agent.exe
回查确认：AgentDesk.Agent.exe 已在会话 15 运行
状态 -> Running
```

控制台（当时还是 WinUI 3 版）能读写状态、截图、屏蔽输入、注销，全部经由环回 TCP 通道完成。踩过的四个坑已写进代码注释：

- `Connected` 属性是 VT_I4 不是 VT_BOOL，直接当 `bool` 判会永远 false（表现为"会话建出来了但一直等待超时"）。
- `SmartSizing` 属于 `AdvancedSettings*`，设在 RDP 控件本身会报 `DISP_E_UNKNOWNNAME`。
- 属性集合随控件版本变化，所以每项都必须独立 try/catch，否则一个不支持的属性会中断整个连接。
- 提权进程创建的命名管道会挡住普通权限客户端（完整性级别策略），因此 IPC 用环回 TCP + 令牌。

### P1 实测记录

在宿主窗口里全程没碰主桌面，子会话内完成了：启动 `notepad.exe` → 枚举窗口拿到矩形 → 点击编辑区 → 输入中文与英文 → 回车换行 → 抓图确认文本落盘到编辑器里。

| IPC 命令 | 参数 | 作用 |
| --- | --- | --- |
| `agentStatus` | — | Agent 通道是否连通、pid、所在会话 |
| `agentCapture` | — | 会话内整屏抓图，返回 PNG 路径 |
| `agentWindows` | — | 顶层窗口列表（标题/类名/pid/矩形） |
| `agentMove` / `agentClick` | `{"x":0,"y":0,"button":"left"}` | 移动 / 点击 |
| `agentType` | `{"text":"..."}` | Unicode 直输，中文可用 |
| `agentKey` | `{"keys":"Ctrl+S"}` | 组合键 |
| `agentShell` | `{"path":"notepad.exe"}` | 在子会话内启动程序 |

本次实测的点击和键盘输入都发生在子会话内。

### P2 实测记录：控制台（历史记录，P5 已重写为 WPF 控制台）

控制台是"看着分身干活"的那一层。窗口骨架照 BetterGI 桌面分身来：自绘标题栏 + 黑底画面 + 居中状态卡，全部用 Fluent 主题资源（`TextFillColor*`、`AccentFillColor*`、Mica）。下面这版是 WinUI 3 实现，P5 换成 WPF 后功能都在，只是换了壳。

| 功能 | 怎么实现 | 实测证据 |
| --- | --- | --- |
| 实时预览 | `DispatcherTimer` 每 0.5 s 调 `agentCapture`，两张 PNG 交替覆盖 | 连续 400+ 帧，约 4~5 fps，单帧 ~250 ms |
| 画面点击控制 | 预览图坐标 → 虚拟屏坐标 → `agentClick` | 在预览上右键，子会话桌面弹出真实右键菜单 |
| 观看模式 | Host 侧拦截 `move/click/type/key`，同时关掉子会话的输入窗口 | 开启后同样的点击与输入全部 `ok:false`；关闭后立即生效 |
| 置顶 / 小窗 | `OverlappedPresenter.IsAlwaysOnTop`、`AppWindow.Resize` | `WS_EX_TOPMOST` 由 True 变回 False；窗口 1200×760 ↔ 500×281 |
| 画面填充 | `Image.Stretch` 在 `Uniform` / `UniformToFill` 间切换 | 两侧黑边消失、边缘被裁掉 |
| 发送 Win+D / Win+Tab | `agentKey` 注入到子会话 | 子会话全部窗口最小化露出桌面 / 弹出任务视图 |
| 会话健康检查 | Host 每 3 s 查 `WTSGetChildSessionId` | 会话被系统注销时状态机回落 `Failed`，不再谎报 Running |

### P3 实测记录：稳定性（第 1 轮：孤儿会话）

| 场景 | 怎么处理 | 实测证据 |
| --- | --- | --- |
| Host 被硬杀，留下孤儿会话 | 启动时先查 `WTSGetChildSessionId`，再读会话状态和进程清单，最后决定注销还是拒绝 | 硬杀 Host 后 `qwinsta` 里会话 25 变 `Disc`、`explorer` 还活着；新 Host 日志 `检测到残留子会话 25：状态 Disconnected，进程 8 个（fontdrvhost.exe,…,Notepad.exe）` → 注销 → 9 秒后会话 26 进入 `Running` |
| 残留会话属于别的桌面分身 | 进程名含 `BetterGenshinImpact` 就不注销，置 `Failed` 并提示先关 BGI | 判断抽成纯函数 `ResidualSessionPolicy`，`dotnet test` 8 项全过（大小写、后缀、空名、文案） |
| 会话断开但进程还在 | 3 秒健康检查除"会话不存在"外，新增 `Disconnected` / `Down` 判定 | `tsdiscon 28` 后 6 秒内日志 `子会话 28 已消失：子会话 28 已断开连接（Disconnected）`，IPC `status` 返回 `Failed` 并带 `lastError` |

### P3 实测记录：权限提示与环境自检（第 2 轮）

| 场景 | 怎么处理 | 实测证据 |
| --- | --- | --- |
| Host 没起来时只有一句"请先以管理员身份启动" | 状态卡换成"后台服务未运行"，主按钮变「启动后台服务（管理员）」，副标题明说"会弹一次 UAC，控制台本身不提权" | 截图 `p3-2-no-host.png`；点按钮 → UAC → 约 24 秒后自动出画面，提示行 `后台服务已就绪` |
| 拉起后再也没有自动刷新，卡片一直停在"未运行" | 每 2 秒轮询，必须 `Running` + Agent 已连入才开预览；建会话期间显示"正在建会话（Connecting）" | 复测：点按钮后不碰界面，画面自己出来（`p3-2-auto-ready.png`，帧 127 / 158 ms） |
| 出问题时要自己翻文档找原因 | 控制中心加「环境自检」，8 项检查一屏列完，`blocking` / `warning` / `notice` 三档颜色 | `environment` 返回 `Windows 11 26H2 build 26300`（`ProductName` 字段还写着历史遗留的 Windows 10 Pro）、`fDenyTSConnections=0`、`TermService 正在运行`、子会话 31 被识别为"Host 自己正在用的" |
| 关掉子会话能力后能不能自助修 | 该项标 `fixable`，点「修复」调 `environmentFix` 重新开启，再自动重拉报告 | 提权关掉开关 → 面板出现告警「子会话能力 未开启：建不出子会话」+ 修复链接（`p3-2-env-warning.png`）；点修复后该行变绿、`status.childSessionsEnabled=true`（`p3-2-env-fixed.png`） |

### P4 实测记录：原生画面与画中画（历史记录，P5 收口为内嵌画面）

> 这一段里的 `AgentDesk.Surface.exe`（独立无边框顶层窗口贴画面）在 P5 已退役：控制台改 WPF 后 `WindowsFormsHost` 能把 RDP 控件直接放进布局，不再需要另开一扇窗，也不再需要跨进程搬位置。

| 场景 | 怎么处理 | 实测证据 |
| --- | --- | --- |
| 抓帧预览延迟感明显、也不是"真画面" | 画面交给独立进程 `AgentDesk.Surface.exe`：无边框顶层窗口宿主 `MsRdpClient10`，像素由 RDP 自己解码，零抓屏 | 控制台画面区里出现子会话桌面，圆角对齐（`native-rounded.png`） |
| 想把控件嵌进 WinUI 窗口 | 走不通：`SetParent` 后 `PrintWindow` 能抓到像素，但被 DirectComposition 盖黑；`WS_EX_TRANSPARENT`、提升 z-order、`SetParent` 到 Form 全试过仍黑 | `probe-now.png`（探针窗口正常）、`full-now.png`（控制台里全黑），决策见 `docs/adr/0003` |
| 画面是独立窗口，鼠标落在它身上 | 画面进程给控件及所有子窗口挂 `WNDPROC`，换算坐标后经 IPC 让 Agent 注入；抬起时把焦点还回控制台 | 点画面 → 子会话桌面真的弹出右键菜单（`native-rightclick.jpg`，`pip-click-child.jpg`） |
| 小窗模式把 500×281 的窗口挤爆（按钮重叠、画面盖满） | 画中画：控制台整个收起来，画面变成独立的置顶小窗；鼠标移上去压一层暗色遮罩并浮出右上角「恢复原样」（自绘，去掉系统按钮的白边高光），拖画面换位置、贴边拖改大小（480–1600 宽，恒定 16:9，光标会变成双箭头），窗内输入完全不转发 | 遮罩开/关的平均亮度 36.8 → 89.4（压暗 58.8%）；贴边光标 `SizeWE`/`SizeNS`/`SizeNWSE`；拖左边缘 −160 → `1872,998 672×378`，右边缘与下边缘都钉住不动；拖到极限卡在 `1600×900`、`480×270`；小窗内单击/拖动期间 `host.log` 新增 0 条；点「恢复原样」控制台回来、右键立刻出现 `agentClick` |
| 拖边框把窗口拖到很窄，标题栏按钮互相压住 | 处理 `WM_GETMINMAXINFO`，下限 900×620 DIP（按 `GetDpiForWindow` 换算） | 抓右边框往左拖 600 px，窗口停在 `宽 900`（`pip-5-min900.png` 排版完整） |
| 鼠标"不太跟手" | ① 不再在窗口过程里同步 `new TcpClient()`（把 RDP 绘制线程一起卡住）② IPC 一条连接跑多条命令 + `noReply` 不回执 ③ 移动指令只保留最新坐标 ④ 高频命令不落日志 | 同机 300 条 `agentMove` 往返：老路子 1.81 ms/条（554 条/秒）→ 新路子 0.80 ms/条（1256 条/秒），约 2.3×；画面进程 UI 线程不再被输入链路阻塞 |

`tools/Invoke-AgentDesk.ps1` 是配套的 IPC 手工客户端，普通权限即可用，调试和验收都靠它：

```powershell
.\tools\Invoke-AgentDesk.ps1 -Command status
.\tools\Invoke-AgentDesk.ps1 -Command watchMode -ArgumentsJson '{"enabled":true}'
.\tools\Invoke-AgentDesk.ps1 -Command agentClick -ArgumentsJson '{"x":800,"y":500}'
```

没有做的部分（不是漏了，是这套结构下没做）：RDP 音频静音、游戏鼠标锁指针、系统组合键经 RDP 转发。画面现在确实是 RDP 原生渲染，但**键盘鼠标仍然走"Hook 消息 → IPC → `SendInput`"**，没有交给 RDP 控件的输入管道，所以这三项都缺了前提。要它们就得把输入真正交给 RDPSession，代价是输入绕一圈 RDP 协议，延迟反而更高。

</details>

## 三条硬约束（写进代码，别绕）

1. **子会话的 DesktopWidth/Height 必须等于主屏分辨率。** 否则同一用户的两个 `explorer` 会争同一份 `iconcache_*.db`，形成对刷死循环，主桌面图标疯狂刷新。
2. **输入屏蔽只能由提权端执行。** 普通权限进程改不了提权进程里的 `Input Capture Window`（UIPI，`ERROR_ACCESS_DENIED`）。
3. **关闭时必须显式注销。** 只关窗口的话会话会停在 `Disc` 状态挂住，占着每用户唯一的名额。

## 路线图

- [x] **P0** 骨架：解决方案分层、会话状态机、提权引导、IPC、拉起回查
- [x] **P1** 会话内 daemon：整屏抓图、`SendInput` 注入（含中文与组合键）、窗口枚举、`CreateProcess` 启动程序、心跳
- [x] **P2** WinUI 3 控制台：实时预览、点击控制、观看模式、窗口开关、快捷键下发
- [x] **P3** 稳定性：环境自检自愈、孤儿会话清理、Failed 后自动重走启动流程
- [x] **P4** 原生画面：RDP 控件独立窗口渲染、鼠标自接再注入、画中画、拖边框尺寸下限、输入链路降延迟
- [x] **P5** 控制台收口：WPF + `WindowsFormsHost` 把画面真嵌进布局；设置改右侧浮层抽屉（被盖住那条用 `SetWindowRgn` 裁掉）；画面自适应缩放（会话分辨率钉住，缩放交给 RDP 客户端）；铺满裁切；会话分辨率档位；只显示图标；状态层徽标落到状态栏
- [x] **P6** 给外部 agent 的命令行入口：`status` / `capture` / `click` / `type` / `key` / `windows` / `shell`，署名（`--client` / `AGENTDESK_CLIENT`）与 `--json`、退出码约定，配 `docs/CLI.md` 与 Claude Code 技能描述
- [ ] **P7** 扩展：WGC 增量帧、多实例（受"每用户一子会话"限制）、录制回放

## 许可与致谢

本项目以 [MIT](LICENSE) 许可发布。

设计思路来自 [BetterGI](https://github.com/babalae/better-genshin-impact) 的桌面分身实现（GPL-3.0）。**本项目未拷贝其任何源文件**，P/Invoke 声明、COM 接口 GUID、计划任务拉起流程均按公开 API 文档与本机实测重写。若你要把本项目并入 GPL 项目，反向兼容是允许的。
