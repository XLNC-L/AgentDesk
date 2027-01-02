# AgentDesk Privacy Policy / AgentDesk 隐私政策

Effective 2027-01-02 · Applies to AgentDesk for Windows, including the console, Host, session agent, CLI, MCP server and HTTP gateway.

[中文版](#中文)

## Access and purpose

AgentDesk lets a client operate a Windows child session on your computer. It uses the same Windows account. Software in that session may have access to your files, network and signed-in applications. Only connect clients you trust and use data you have permission to share.

To create and operate the session, AgentDesk can process account and session identifiers, display and connection state, process names, window titles, screen images, OCR text, accessibility control values, clipboard contents, pointer and keyboard actions, commands, files and job output. It monitors interaction with the console to pause automation during human takeover. Takeover reports can include before/after screenshots, intermediate frames, window and focus changes and control value changes. Clients can receive these reports when control returns.

## Who receives data

AgentDesk uses local Windows APIs, loopback RDP and local IPC. The HTTP gateway listens on the local machine. The MCP server exchanges requests and results with its client over standard input and output. AgentDesk does not require a developer-operated cloud service for these functions. Screenshots, extracted text, file contents, logs and other results can reach the connected client. That client may transmit them to an AI provider or other processors, including outside your country. Their own settings and policies govern use, retention and deletion. Applications and commands running in the session can also send data over the network.

## Storage and deletion

AgentDesk stores local data under `%LOCALAPPDATA%\AgentDesk` and in locations chosen for exports, recordings or transfers. Some commands also use temporary files.

- Settings, saved credentials and client preferences persist across restarts. Endpoint files contain local access tokens. Keep them private.
- `logs` may include client names, paths, command arguments, timestamps, results and errors. The audit log rotates at about 4 MiB with one backup. Marking supported text input as secret redacts that argument in the audit log. Secrets may still appear in screenshots, commands, other logs or client histories.
- Picture-in-picture previews use in-memory JPEGs in 0.1.13. Other captures may be saved in `shots`. Periodic cleanup targets 190 recent top-level files and 300 MiB. Separate cleanup retains up to 60 recent JSON reports in `takeover` and prunes older frames in `shots\takeover` when sampling starts, keeping 600 previous frames. These are best-effort limits, not expiry dates.
- The session agent keeps running jobs and up to 32 completed jobs in memory, with up to 1,048,576 UTF-16 code units of output each. This history ends when the agent exits. Files created by jobs remain.

To remove local records, save your work, log off the child session, quit AgentDesk and disconnect clients. Delete unwanted logs, shots, reports, exports and temporary copies. Removing `ui.json` also resets settings and saved credentials. Check backups and client histories separately. Logging off or uninstalling may leave records. Contact your client or provider to remove copies they hold.

## Choice, credentials and security

You decide whether to enable background startup, supply credentials and connect automation clients. An enabled client can wake a session without a new prompt for each action. Pause or take over to interrupt input. To stop access, disconnect clients, disable automatic startup, log off the session and exit AgentDesk. Pausing alone does not block observation.

Saved Windows session passwords use Windows DPAPI under the current user and are decrypted locally for connection. A program running as that user may access protected data. The Host runs with elevated privileges. Protect your Windows account, restrict access to the device and avoid exposing sensitive information on screen.

For questions, use [AgentDesk Issues](https://github.com/XLNC-L/AgentDesk/issues). Issues are public. Do not include personal information, tokens, credentials or unredacted logs.

## 中文

2027 年 1 月 2 日生效。适用于 Windows 版 AgentDesk 控制台、Host、会话代理、命令行、MCP 服务和 HTTP 网关。

### 访问范围与用途

AgentDesk 让客户端操作本机 Windows 子会话。子会话使用同一个 Windows 账户，其中的应用可能访问你的文件、网络和已登录的应用。请只连接可信客户端，确保你有权分享相关数据。

为创建和操作分身，软件可处理账户与会话标识、显示和连接状态、进程名、窗口标题、截图、OCR 文字、辅助功能控件值、剪贴板内容、键鼠操作、命令、文件和作业输出。软件检测控制台交互，以便在人工接管时暂停自动输入。接管报告可包含前后截图、过程帧、窗口和焦点变化及控件值变化。交还控制权时，客户端可以收到报告。

### 数据接收方

AgentDesk 使用 Windows 本机接口、环回 RDP 和本机进程通信。HTTP 网关在本机监听，MCP 通过标准输入输出与客户端通信。这些功能无需开发者运营的云服务。客户端可取得截图、提取的文字、文件内容、日志等结果，并可能将其发送给境内外 AI 服务商或其他处理方。其使用、保留和删除方式取决于相应客户端及服务商的设置和政策。会话内的应用和命令也可以联网传输数据。

### 保存与删除

本机数据主要位于 `%LOCALAPPDATA%\AgentDesk`。导出、录制及传输的文件也可能位于指定位置，部分命令会使用临时文件。

- 设置、已保存凭据和客户端偏好可跨重启保留。端点文件包含本机访问令牌，请勿分享。
- `logs` 可能包含客户端名称、路径、命令参数、时间、结果和错误。审计日志约 4 MiB 时轮转，保留一份备份。受支持的文本输入标为秘密时，审计日志会遮盖对应参数。截图、命令、其他日志及客户端历史仍可能包含敏感内容。
- 0.1.13 的画中画通过内存传递 JPEG。其他截图可能保存到 `shots`。定期清理以顶层最近 190 个文件及 300 MiB 为目标。`takeover` 保留最近 60 份 JSON 报告，开始采样时清理 `shots\takeover` 中较早的过程帧，保留最近 600 张旧帧。清理可能失败，没有固定到期日。
- 会话代理在内存中保留运行中及最近结束的 32 个作业，每个作业最多保留 1,048,576 个 UTF-16 代码单元的输出。代理退出后历史消失，作业产生的文件仍会保留。

删除前请先保存工作、注销分身、退出 AgentDesk 并断开客户端。可按需删除日志、截图、报告、导出文件及临时副本。删除 `ui.json` 会同时重置设置及已保存的凭据。注销或卸载后可能仍有记录，请单独检查备份和客户端历史，向相应服务商申请删除其保存的副本。

### 授权、凭据与安全

你可选择是否启用后台启动、提供凭据和连接自动化客户端。已接入的客户端可以按需唤起分身，操作时不一定逐次提示。暂停或接管可中断自动输入，暂停期间仍可观察画面。要停止访问，请断开客户端、禁用自动启动、注销分身并退出软件。

保存的会话密码由当前 Windows 用户的 DPAPI 保护，连接时在本机解密。同一用户权限下的程序可能访问这些数据。Host 以管理员权限运行。请保护账户和设备，避免在画面中暴露敏感信息。

如有疑问，可通过 [AgentDesk Issues](https://github.com/XLNC-L/AgentDesk/issues) 联系项目。这里公开可见，请勿提交个人信息、令牌、凭据或未脱敏的日志。
