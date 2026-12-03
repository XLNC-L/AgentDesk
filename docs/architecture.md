# 架构

## 1. 为什么是子会话

Windows 的交互桌面是**单实例**的：一个 session 只有一个输入队列、一个前台窗口、一套指针状态。任何"在应用层让路"的尝试（最小化、隐藏窗口、消息注入）都改变不了这一点——输入仍然会打到主桌面。

子会话（child session，Windows 8 / Server 2012 起提供）是系统给出的隔离层：

- 通过 `WTSEnableChildSessions(true)` 打开能力
- 从**现有用户的会话内**，用远程桌面 ActiveX 控件设置 `ConnectToChildSession` 属性后 `Connect()`
- 系统自动登录子会话，但**是否弹凭据框取决于机器**：环回会话能不能静默复用当前登录凭据，由系统决定。微软账户且保持登录的机器通常不弹；带密码的本地账户每次启动控制台都会弹一次 Windows 凭据框（用户名已由 `PreFillCredentials` 预填，只需输密码）。这是安全策略，不是接口用法错误
- 子会话有自己的屏幕、指针、焦点；不能锁定，没有屏保和登录界面

因此 agent 在子会话里执行的 `SendInput`、`ClipCursor`、窗口激活都是真实的，且只作用于子会话。

官方说明：[Child Sessions (Microsoft Learn)](https://learn.microsoft.com/windows/win32/termserv/child-sessions)

## 2. 分层与提权边界

```
AgentDesk.App      普通权限   WinUI 3 控制台，纯 UI + 通过 IPC 下发命令
        │ 环回 TCP + 令牌（JSON 行）
AgentDesk.Host     管理员     会话生命周期、计划任务拉起、输入屏蔽、注销
        │
        └─ 隐藏 RDP 控件窗口（创建并保持连接，是子会话存在的唯一理由）

AgentDesk.Agent    子会话内   采集 / 注入 / UIA / 心跳（无界面）
```

规则：

1. **App 与 Host 都是管理员，但只在门口提权一次。** `AgentDesk.App` 的清单是 `requireAdministrator`，双击由系统弹确认，拒绝就不启动；Host 由它直接拉起、继承管理员令牌，所以不会中途再弹 UAC。
2. **会话创建必须经由 RDP 控件。** 子会话不能凭空创建，只能由"现有会话里的 RDP 控件 + `ConnectToChildSession`"产生，所以 Host 内部要有一个隐藏的控件窗口。
3. **输入屏蔽必须在提权端执行。** `EnableWindow(false)` 作用于子会话的 `Input Capture Window`；普通权限进程会被 UIPI 拒绝（`ERROR_ACCESS_DENIED`）。
4. **画面不走 RDP 像素。** RDP 画面是编码后的、有伪影和延迟，只适合给人看；agent 的视觉输入由会话内 daemon 用 WGC/DXGI 抓原始帧。

## 3. 会话状态机

```
Idle
  → Enabling        打开 WTSEnableChildSessions（幂等）
  → Connecting      RDP 控件 ConnectToChildSession
  → WaitingForSession   轮询 WTSGetChildSessionId（有竞态，不能连上就查）
  → Ready           会话 id 有效
  → Launching       计划任务 RunEx 把 Agent 拉进该会话
  → Running         回查确认 Agent 进程存在
  → LoggedOff       显式 WTSLogoffSession
  ↘ Failed          任一步失败，保留原因，可重试
```

关键细节：

- **竞态**：`Connected=1` 之后立刻 `WTSGetChildSessionId` 会失败（会话还没注册完）。必须轮询，实测约 300ms 后可用。
- **就绪判定**：会话 id 有效不等于登录完成。拉起前要等会话内出现 `explorer`（登录后的标志），否则 `RunEx` 可能返回 `E_INVALIDARG`。
- **回查**：`RunEx` 返回成功不代表进程起来了。拉起后 3-5 秒回查目标进程是否存在于该会话，不在则重试（最多 2 次）。

## 4. IPC

- 传输：环回 TCP（`127.0.0.1` + 系统分配端口），请求/响应各一行 JSON
- 端点发现：Host 启动后把 `{"port":...,"token":"..."}` 写入 `%LOCALAPPDATA%\AgentDesk\host.endpoint`，退出时删除
- 鉴权：每个请求带一次性随机令牌（32 字符十六进制，进程内生成，`FixedTimeEquals` 比对）
- 请求：`{"token":"...","command":"status"}`
- 响应：`{"ok":true,"message":"...","data":{...}}`（`status` 直接返回 `StatusDto`）
- 命令集（P0）：`status` / `start` / `snapshot` / `setInputBlock` / `logoff` / `shutdown`
- 命令集（P2）：`watchMode`（`{"enabled":true}`）。开启后 Dispatch 层直接拒绝 `agentMove` / `agentClick` / `agentType` / `agentKey`，并顺手关掉子会话里的 RDP 输入窗口——拦截发生在 Host，不依赖客户端自觉。
- 命令集（P3）：`environment`（环境自检，返回 `EnvironmentReportDto`）、`environmentFix`（`{"id":"child-sessions-enabled"}` 按 Id 分发修复）。
  - 检查项：管理员权限、Child Session 接口是否存在、子会话能力开关、TermService 状态与启动类型、`fDenyTSConnections`、系统版本、子会话占用（含 BetterGI 归属）、`DevicePasswordLessBuildVersion`（仅提示）。
  - 只有"子会话能力未开启"和"TermService 已停止"标 `fixable`；改服务启动类型、改远程桌面开关、升级系统版本一律只给步骤，不动系统设置。
  - 启动时不再依赖 App 自动刷新：控制台在 Host 不在时把主按钮换成「启动后台服务（管理员）」，用 `ShellExecute` 的 `runas` 拉起 Host，然后每 2 秒轮询到 `Running` + Agent 已连入才自动开预览。

**为什么不是命名管道**：Host 是提权进程，它创建的命名管道带高完整性标签，普通权限的 App 连接会被强制完整性策略拒绝（实测 `Access to the path is denied`）。给管道加 DACL 也只能解决 ACL、解决不了完整性级别，因此改用环回 TCP + 令牌。

单实例：Host 用全局互斥体保证只有一个实例；App 发现端点文件不存在或端口连不上时提示 Host 未运行。

## 5. Agent 通道（P1）

子会话里没有"外部控制入口"，所以它必须自己长出"手和眼"。

- 方向：**Agent 反向连 Host**。Agent 由计划任务拉进子会话后，读 `%LOCALAPPDATA%\AgentDesk\agent.endpoint`（同一用户的 profile，两个会话共享文件系统）拿到端口和令牌，连回 `127.0.0.1`。这样 Host 不用跨会话找进程，也不需要防火墙放行。
- 传输：与 IPC 同一套形态，环回 TCP + 令牌 + 行分隔 JSON；Agent 连上后先发 `hello`（pid、会话号），Host 校验令牌后登记为当前 agent。
- Host 侧命令（前缀 `agent*`）转发给 Agent：

| IPC 命令 | Agent 命令 | 说明 |
| --- | --- | --- |
| `agentStatus` | — | 通道是否连通、agent pid、所在会话 |
| `agentCapture` | `capture` | Agent 在会话内 `BitBlt` 整屏写 PNG，拿到的是**真实桌面**而不是缩放后的 RDP 画面 |
| `agentWindows` | `windows` | `EnumWindows` 枚举顶层窗口：标题 / 类名 / pid / 矩形 |
| `agentMove` | `move` | 绝对坐标移指针（换算成虚拟桌面 0..65535） |
| `agentClick` | `click` | 左/右/中键点击 |
| `agentType` | `type` | `KEYEVENTF_UNICODE` 直接输入文本，绕开输入法 |
| `agentKey` | `key` | `Ctrl+Shift+S` 这类组合键 |
| `agentShell` | `shell` | 在子会话里 `CreateProcess` 启动程序 |

- 输入天然隔离：这些 `SendInput` 调用发生在子会话的窗口站里，事件只会进子会话的输入队列，主桌面的鼠标键盘完全不受影响。这正是普通 UIA/消息路线做不到的部分。
- 为什么 `shell` 用 `UseShellExecute=false`：`ShellExecuteEx` 在子会话里会抛 `Operation is not valid due to the current state of the object`（找不到交互式 shell 状态），`CreateProcess` 正常。
- 断线自愈：`AgentChannel.Send` 遇到 `IOException` / `SocketException` / `ObjectDisposedException` 就 `DisposeAgent()` 并抛错，Host 不再对外宣称"已连入"。
- 会话存活检查：Host 每 3 秒用 `WTSGetChildSessionId` 复核，状态在 `Running/Ready/Launching` 但会话已不存在时调 `SessionController.MarkLost(...)` 回落 `Failed`，避免 UI 一直显示 Running 而画面是死的。

## 6. 约束校验

`AgentDesk.Core.SessionConstraints` 在创建会话前强制校验：

- 子会话 `DesktopWidth/Height` **必须等于主屏分辨率**（否则图标缓存对刷，见 limitations 第 1 条）
- 主屏分辨率从 `Screen.PrimaryScreen.Bounds` 取，不用注册表猜测

## 7. 设计决策记录

见 [docs/adr](adr/)：

- [0001 用子会话而不是隐藏桌面](adr/0001-use-child-session.md)
- [0002 RDP 画面与帧流分离](adr/0002-separate-view-from-frames.md)
