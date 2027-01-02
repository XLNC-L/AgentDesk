# Changelog

格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [SemVer](https://semver.org/lang/zh-CN/)。

## [Unreleased]

## [0.1.13] - 2027-01-02

- 按需加载 Host 远程桌面控件，确认注销后释放。待命时减少重复布局并回收闲置内存。
- 新增中英文隐私政策，说明桌面数据、客户端传输、存储与删除方式。

- 退出时等待后台完成注销。命令超时后恢复状态轮询，等待窗口与控件时遵守请求期限。
- 画中画通过内存传递 JPEG，支持混合缩放显示器与专注模式恢复。请同步升级控制台、Host 和 Agent。
- 修复作业取消失败、末尾输出不完整和历史累积，保留最近完成的 32 个作业。
- CLI 与 MCP 共用 OCR 命中解析和画面稳定判断。

## [0.1.12] - 2026-12-27

- 新增「Agent 操作时自动显示画中画」设置。默认开启，手动收起后本轮不再弹出，确认注销后自动关闭小窗。
- Host 重启后恢复分身归属和托盘应用记录。注销结果以 Windows 会话列表为准。
- 控制台串行接管画面，取消过期连接。预览解码移到后台，停止预览时清理缓存。
- CLI 和 MCP 共用后台唤起流程。切换登录任务时先验证新任务，保存设置时保留密码变更。
- 连接时重新读取登录凭据。建分身前检查每用户会话限制，仅纠正本机值，保留组策略。

## [0.1.11] - 2026-12-27

### Added

- 命令行在后台服务没跑时会自己借已注册的登录任务静默拉起（`schtasks /Run`，不弹 UAC），不再要求有人先去控制台点「启动并连接」。实测从零到就绪 11~14 秒。
- 内部命令 `yieldSurface` / `sessionState`：控制台与后台 Host 之间的画面所有权协调。

### Fixed

- 子会话一直起不来（`Value does not fall within the expected range` / `0x80070002`）：后台 Host 连子会话时没有下发账号密码，控件停在登录界面，20 秒后判定"未检测到 explorer"，再去拉起 Agent 时目标会话已经不可用。现在 Host 从 `ui.json` 解出 DPAPI 保存的密码，预填用户名并送进控件。
- 系统把 `fSingleSessionPerUser` 设成 1 时，同账号的第二个会话被系统立即断开（事件日志"原因代码 12"），分身永远建不出来。启动前检查并纠正。
- 后台常驻时打开控制台看不到画面：Host 自己占着子会话，而一个子会话同时只接受一个 RDP 客户端，控制台再连只会得到 `ExtendedDisconnectReason=0` 并无限重试。现在控制台连之前先让 Host 断开自己的控件，会话转 Disconnected 后接管；抓图走 Agent 通道，不受影响。
- 「永久管理员权限」勾选后保存没有反应：后台常驻已开时代码会静默把勾去掉。改成明确询问二选一，并在没有管理员权限时自己弹 UAC 提权重启、由新进程补建登录任务。
- `PromptForCredentials` 在 MsRdpClient10 上不存在，直接设置会抛 `DISP_E_UNKNOWNNAME` 打断整条连接。改成设不上只记日志。
- 清理历史遗留的 14 个 `AgentDesk-Launch-*` 计划任务。

## [0.1.10] - 2026-12-22

### Added

- 后台 Host 按需创建 Windows 子会话。AI 开始操作时，托盘控制台自动显示画中画。
- 新增 MCP 工具 `agentdesk_logoff`。任务结束后可显式注销分身、保留服务，人工接管或其他调用方持有租约时拒绝注销。
- 后台日志记录托盘状态。资源管理器重启或图标丢失时，控制台会尝试恢复图标。

### Changed

- 移除 AI 使用时的重复气球通知，保留收进托盘的后台运行提示。
- 去掉每 40 秒的模拟鼠标移动。后台 RDP 控件不主动请求焦点。
- 更新 MCP、命令行和规则文件的任务结束说明。

### Fixed

- 打开托盘窗口和查询状态不会误建会话。注销时停止画中画抓帧和 Agent 补拉。
- 等待 Windows 登录画面退出后再放行后台首条命令，减少首次抓屏失败。
- 注销后尝试恢复被分身登录带走的 EarTrumpet 和 TranslucentTB，兼容同名进程短暂重叠或提前退出。

## [0.1.9] - 2026-12-14

### Added

- **Agent 规则文件接入**：设置页新增「Agent 规则文件」组，手动选择 CLAUDE.md、.cursorrules、AGENTS.md 这类文件，一键写入 AgentDesk 的接入说明。写入内容夹在 `<!-- agentdesk:begin -->` 和 `<!-- agentdesk:end -->` 之间，重写只替换这一段，文件里其他地方一个字不动；编码（UTF-8 / UTF-8 BOM / UTF-16）、换行（CRLF / LF）、末尾换行都按原样保留，写回走临时文件原子替换
- 「一键还原」：把所有文件里的 AgentDesk 段落撤掉，撤完压掉多余空行。标记只有一半、或顺序反了，直接报错不动文件
- 卸载时自动还原这些规则文件，不用手动清理

### Changed

- **安装默认个人模式**：装到 `%LOCALAPPDATA%`，不再弹「为所有用户 / 仅为我」的选择框，也不再弹 UAC。要给所有用户装用 `setup.exe /ALLUSERS`
- 换行风格按文件里第一个换行符判定，写回时不再把整份文件统一成一种换行

### Fixed

- **卸载残留**：补上计划任务（`AgentDesk-Background`、`AgentDesk-Launch-*`）、`HKCU\Software\AgentDesk` 注册表项、PATH 条目的清理；个人数据（日志、会话记录、界面配置）按用户选择保留
- **UTF-16 规则文件还原失效**：原来用 AnsiString 按 ASCII 搜标记，UTF-16 文件里标记是双字节编码，搜不到就漏掉。改为由随包的 `revert-rules.ps1` 按编码解码后处理
- 规则还原后文件尾部多出空行

## [0.1.8] - 2026-12-14

### Fixed

- **重连必报 258「没有远程桌面客户端访问许可证」**：控制台启动后第一次连接必定成功，之后同一进程里的重连全部失败。RDP 控件实例在经历过一次失败后内部连接状态就脏了，退避等待救不回来。现在失败一次即整体销毁并重建控件（`DropSurface`），退避改为 10/15/20/25/30 秒递增。另查明本机 `RCM\Licensing Core\LicensingMode` 被设成非标准值，客户端版 Windows 不存在 CAL 服务器，已清除并恢复默认
- **子会话空闲几分钟就锁屏，锁上之后抓屏与点击全废**（`BitBlt` 错误码 0），只能注销重开。Agent 新增常驻 `IdleGuard` 线程，每 40 秒声明会话在用并把光标原地抖动一个像素，只作用于子会话，不影响控制台会话
- **每次重连都要手点「解锁电脑」**：设置里新增「子会话登录」，密码用 Windows DPAPI 加密后存本机（换用户或换机器都解不开）。存过密码后连接直接带上凭据自动登录，不再弹框

### Changed

- 重连退避从固定 6/12/24/30 秒改为按失败次数线性递增，避免失败连接还没释放就发起下一次

## [0.1.7] - 2026-12-13

### Fixed

- **画中画偶发"任务视图里有、屏幕上看不见"**：窗口状态、坐标、DWM 遮蔽全都正常，但内容没被合成。除了去掉分层透明窗口，`Show()` 之后重新断言一次 `Topmost`（Windows 的置顶是"最后设置的那个在上"），并在布局完成（`DispatcherPriority.Loaded`）后重新定位一次；两种情况都补了日志
- **画面不随窗口缩放、旁边多出滚动条**：`SmartSizing` 之前优先写到 `AdvancedSettings7` 上，而该对象没有这个属性，写入异常又被静默吞掉——日志写着"自适应缩放已打开"，实际一直没生效，2560×1440 的会话只能 1:1 铺在 1266×711 的格子里。改为写 `AdvancedSettings2` 并回读校验，真实生效值写进日志
- **系统记录着已注销的子会话 id 时被当成活会话复用**：读到"状态 Unknown、0 个进程"仍判定复用，RDP 连到一个不存在的会话，Windows 现场新建一个，于是每次都要重新输账号，而把 Agent 拉进那个空壳 id 必然失败。现在用 `IsGone` 校验，空壳直接忽略并写日志
- **观看模式误拦 AI**：原来观看模式和人工接管都会拒绝 agent 的输入命令，与"观看"这个语义不符。现在观看模式只禁用画面上的键鼠，agent 照常操作；点「接管」才连 AI 一起拦
- **复制 MCP 配置给出不存在的路径**：按"同目录 → `mcp\` 子目录 → 向上逐级查找"取第一个真实存在的，找不到时明确提示"先安装或构建 MCP"，不再复制一条坏路径

### Changed

- **接入提示词从 155 行精简到 37 行（约 1550 字）**。只留"不照做就会出错"的内容：怎么接进来、坐标怎么算、动手的规矩；细节一律指向 `--help` 和 HTTP 根路径

## [0.1.6] - 2026-12-06

### Added

- **画面上能看见 agent 正在点哪儿**：Agent 在子会话里挂了一个分层窗口，每次 `click` / `move` / `drag` / `wheel` 就在那个位置亮一个圆润的指示圈（一层柔光 + 圆头细环 + 环内薄雾 + 中心实心点，点击时扩散一圈波纹），1.4 秒没动作就淡成一颗常驻淡影（去掉柔光和薄雾、环收细、约 38% 不透明度）留在最后位置——人随时能看出 agent 停在哪儿，不用赶在它动的那一下盯着看。配色看指针底下的画面自动切：暗底用亮天蓝（`#38BDF8`），浅底用深蓝（`#0369A1`）并换成白色垫边，白底、黑壁纸、深色编辑区都看得清。窗口是 `WS_EX_TRANSPARENT` + `WS_EX_NOACTIVATE` + `WS_EX_TOOLWINDOW`：点击穿透、不抢焦点、不进任务栏、不出现在 `windows` 清单和接管 diff 里；抓图时照常拍进去——正好能看出 agent 点了哪儿。淡出时先贴一帧全透明再撤窗口，RDP 画面上不会留在原地变成残影。人接管画面（`takeover`）的那段时间会自动把圈收起来，交回 agent 再放开——人自己在动手时，画面里不该还挂着 agent 的圈。控制台进画中画时自动放大到 136 px（画面缩到一半，圈不放大就看不见），退出回 80 px；也能手动 `agentdesk-cli pointer --size N` / `--on` / `--off`。画面指纹会把圈占的那块挖掉，所以 `wait --stable`、`click --verify`、过程帧都不再被圈的淡出误判（实测 `--stable` 通常 1.5~3 秒返回、静止 26 秒的接管只留 1 张过程帧）

- **登录时那个系统报错框自动消失**：子会话每次新登录，Windows 的「跨设备接续」(CrossDeviceResume) 会弹一个「Windows 无法访问指定设备、路径或文件」的框，压在桌面上、混进 `windows` 清单和截图。Agent 启动后 60 秒内每 2 秒扫一次，只认「类名 `#32770` + 标题含固定字样」，命中就发 `WM_CLOSE`（等于点「确定」），别的一概不碰；动过手会写一行 `%LOCALAPPDATA%\AgentDesk\agent\agent.log`

- **夜间验收脚本不再留孤儿进程**：之前超时只 `Stop-Job`，掐掉的是那段 PowerShell，`agentdesk-cli.exe` 会留在后台越攒越多。改成自己 `Process` 起、超时 `Kill(entireProcessTree)`，单次调用也从 ~500 ms 降到 ~130 ms

- **夜间验收脚本不再被"控制台被最小化"判死**：窗口小于 400×300（最小化是 160×28）时先 `ShowWindow(SW_RESTORE)` 再量一次，还原后还点不到才跳过这一轮——半夜有人用机器不至于把整轮记成 FAIL

- **人在画面上动手就自动接管**：控制台在预览画面上挂了低层键鼠钩子，你一在画面里点或按键，控制台立刻发 `takeover`（25 秒，`auto=true`），agent 那边输入立即被拒、就地看着你改；停手 25 秒自动交回，不用去开终端
- **接管期间的暂停信号**：`status` 新增 `paused` / `takeoverId` / `takeoverAuto`；MCP 每次调用前看一眼，人正在操作就在回执最前面插一行「⏸ 人正在操作画面（还剩 N 秒，接管 xxx）。先观察，别发点击/输入」；CLI 拒绝输入命令时的文案改成「先别继续发输入命令，用人/截图看他在改什么，等他交回」
- **接管的完整记录**：每段接管落盘 `%LOCALAPPDATA%\AgentDesk\takeover\<id>.json`（起止时间、谁开的、共几秒、窗口增删、控件值改动、前后两张截图），只留最近 60 份；`agentdesk-cli takeover report` 列最近几次，`--id xxx` 看那一份（缩进、中文不转义），MCP 对应 `agentdesk_takeover {action:"report", id:"..."}`
- **交还时的变更摘要扩到控件级**：除了窗口增删，接管前后各抓一次 UIA 值（深度 3、上限 300），回执直接写「标题：「旧」→「新」」、出现/消失了几个控件；前台窗口也从 A 挪到 B 时单独说一句。对照截图统一命名为 `takeover-before-<id>.jpg` / `takeover-after-<id>.jpg`
- 控制台顶栏新增「接管 / 交还」按钮：点一下接管 90 秒，再点交还并在副标题里显示这次人动了什么，不用开终端
- `agentdesk-cli windows` 新增 `fg` 列（打 `*` 的是前台窗口），接管 diff 才能看出焦点挪动
- **人操作完走开，agent 也能知道自己错过了什么**：`status` 新增 `lastTakeoverId` / `EndedAtUnixMs` / `Seconds` / `Auto` / `Note`；MCP 发现自己还没提示过这次接管（十分钟内结束的），就在下一条工具回执最前面补一段「⚠ 画面刚被人接手过：操作了 N 秒 + 改了什么 + 先截图再看」。以前人点完就走，交还回执只发给控制台，agent 一条都收不到，会拿旧画面继续点
- `agentdesk-cli status` 多一行「上次接管 xxx（自动/手动，N 秒）+ 摘要」
- **设置里能管接管了**：「我在画面上动手时自动接管」开关（关掉只剩顶栏按钮和 CLI / MCP 的手动 takeover，用别的输入设备误触发时关它）+「停手多少秒自动交回」（5~600，默认 25，勾掉开关时输入框灰掉）
- **MCP 调用方名字按协议自报**：客户端在 `initialize` 里的 `clientInfo.name` 优先（`claude-code` → Claude Code、`cursor-vscode` → Cursor、`doubao-desktop` → 豆包…），猜父进程链只当兜底；都认不出时明写「MCP 客户端（未自报名字）」
- **画面连不上时能看清是谁占着会话**：`occupant` 命令列出本机所有加载了 `mstscax` 的第三方进程（PID / 名字 / Windows 会话 / 路径），控制台的失败卡片直接写出来（实测「占着会话的是 pip_main（PID 30468，Windows 会话 1）…关掉它再点『再试一次』」）。只提示、不替人下手——去结束别的程序这件事留给人决定。CLI 是 `agentdesk-cli occupant`
- **接管期间的过程帧**：接管开始后每秒抓一张，跟上一张留下的比 64×36 灰度指纹（底部 8% 的任务栏不参与，时钟和托盘动画影响不到判定）；变化格子占比过 2% 或平均灰度差过 0.5 才算变了——前者管"成片变色"，后者管"窗口一点点拖开"的细长变化；变了就存成 `shots\takeover\frame-<id>-<seq>.jpg`，每段最多 60 张 / 40 MB。交还回执写「过程帧 6 张（1 秒、2 秒、5 秒…）」并进 `takeover report` 的 `frames`

### 检测复盘修复（2026-12-05，外部黑盒检测 117 分钟后）

- **点控制台自己的按钮不再被当成「接管画面」**：输入钩子原来只判"坐标在不在画面矩形里"，设置抽屉、环境检查面板都浮在画面之上，点它们照样算人动手——正好是最容易误触的一类。现在再加一道 `WindowFromPoint`：命中的必须是 mstscax 那层宿主窗口（或它的子窗口）才算画面，点在 WPF 的按钮/抽屉/弹窗上不算
- **接管刚开就被收掉的竞争**：新段是先写 `since`、拍完快照才写 `until`，而每秒跑一次的到期检查在这几百毫秒里看到 `until == 0`，判成"已到期"，刚开的接管当场交回（实测 0.4 秒就收了）。改成开段先写 `until`，且 `until == 0` 一律当"还没到期"
- **交回时长分清「0 秒」和「没动手」**：`lastTouch` 在开段时本来就会被初始化，拿它跟 `since` 比永远"动过"，所以点了没点都报 1 秒。现在另记一个 `touched` 标记：`auto=true` 或"同一段收到第二次"才算真动手；一次没碰就报 0 秒，回执写「这次人没动手，座位只是挂着」，CLI/MCP 文案同步
- **到期自动交回真正落地**：以前 `until` 过期只是把闸门放开，没有人落报告、停过程帧、清 `since`，下一段接管于是继承了上一段的编号和开始时刻（实测报过 680 / 1337 / 1456 秒）。现在 Host 每秒查一次，停手够时长就自动收尾；手动 `takeover` 也会先把上一段收尾再开新段。两条路走同一个 `FinishTakeover()`
- **`host.log` 会轮转了**：超过 4 MB 改名成 `host.log.1`（只留一份）再写新的。之前只有 `AppendAllText`，长期挂着跑可以无限长
- **`wait --stable` / 过程帧共用一套画面判稳口径**：原来 `--stable` 拿整张 JPEG 的哈希比，子会话里任务栏时钟每秒走一下、光标一闪就永远不相等，`--stable` 实际上等不到；过程帧那边用平均差 0.5，时钟一跳平均差 1.3，静止画面也被刷帧。现在指纹生成时挖掉底部 8% 的任务栏，判定改成「变化格子占比 ≤2% 且平均灰度差 ≤0.5」，CLI、MCP、Host 共用 `Fingerprint` 一个实现。实测静止 20 秒只留 1 帧、`wait --stable` 从 11 秒缩到 1.5~3 秒（间隔 400 ms、要连续两次指纹一致，实际时长受 `--interval` / `--timeout` 影响）；窗口一最小化立刻存下第二帧
- **`lease --renew` 不再偷偷改 TTL**：不写 `--ttl` 时沿用上一次的值。原来固定回落到 120，`--ttl 60` 续期一下变成 120 秒，多占一分钟没人知道
- **`env` 文本输出逐条列全**：之前不带 `--json` 只打一句「完成」，系统版本、子会话配额、RDP 开关全看不到；现在按「检查 / 结果 / 说明 / 建议」四列列出，有「不满足 / 要处理」时退出码 1
- **`env` 的系统版本按实际显示**：`ProductName` 在 Windows 11 上仍写着「Windows 10 Pro」，现在按 build（≥22000）判主版本、`EditionID` 判版本名、再挂 `DisplayVersion`（如「Windows 11 Pro 26H2」）
- **`window --action close` 遇到没保存的窗口会拒关**：标题带 `*` 说明有改动没保存，这时发 `WM_CLOSE` 会弹「要保存吗」，agent 再点一下很容易把人的东西丢掉。现在拒关并给出两条路（先 `Ctrl+S` 或加 `--force`）
- **`shell` 启动的程序秒退不再一律当失败**：记事本这类自己只做转发的程序，父进程立刻退出、界面由另一个进程打开，现在会认出接手进程并照实回「窗口已出现」
- **MCP「接管提示只提示一次」改成落盘**：接手的 id 记在 `%LOCALAPPDATA%\AgentDesk\mcp-seen-takeover.txt`。MCP 客户端常常一条命令起一个进程，原来只记在内存里，同一个 id 能连提示三次
- **HTTP 补上 `lease` / `occupant`**：`GET /` 自描述清单从 17 条补到 30 多条，`ps` / `kill` / `job-*` / `display` / `pull` / `window` / `uia-set` 等原本只藏在别名表里的也写出来了
- 文档对齐：README「停手 25 秒」改成「默认可改」、ROADMAP 把「自动抢/按钮还没做」的过期说法改成已完成、`docs/MCP.md` 工具数 37 → 38、`docs/HTTP.md` 命令清单补齐
- **补了 6 条指纹单测**：同一张图算没变、任务栏时钟跳一格不算变、窗口平移一整列算变、半边重画算变、长度对不上算变、差异数值（占比 / 平均差）对得上。以后谁再调阈值，测试会先拦住（单测 8 → 14）

### Changed

- **安装器不再问要不要注册 MCP**（`installer/AgentDesk.iss` 删掉 `mcpregister` 任务与 `claude mcp add` / `codex mcp add`，zip 版 `tools/setup.ps1` 第 4 步同样不再询问）：装完打印三条——先 `agentdesk-cli prompt` 把整段说明复制给 AI、客户端要注册就填 `agentdesk-mcp.exe` 的路径、示例命令。注册这一步交回给人，装完不再偷偷改你的 AI 客户端配置
- `PromptText`（`agentdesk-cli prompt` / 控制台「复制提示词」/ MCP instructions 共用）补上接管与租约规矩：动手前先 `status`、看到人在操作就停手观察、交回后照摘要重看状态；多个 agent 抢同一台机器时 `lease` 租座位并 `renew` / `release`；常用命令补 `takeover --release` / `takeover report` / `lease`，MCP 工具清单补全到 38 个
- README 首图说明改成实际行为：看到不对直接在画面上动手，输入自动转给你、agent 就地暂停，停手 25 秒自动交回并附变更摘要

### Fixed

- `takeover report --id` 之前把美化后的多行 JSON 当传输层回执发出去，CLI 读到只有一个 `{`、直接抛 `JsonReaderException` 崩掉。现在外层固定单行，缩进只作用在报告正文里
- 接管截图文件名里重复了两段时间戳（`takeover-before-<id>-<HHmmss>.jpg`），改成直接按名字落盘
- **交还时长不再把干等算进去**：原来报的是「接管窗口挂了多久」，人滑两下就走、座位挂着等 25 秒到期，一路续期能报出 398 秒；现在按「最后一次动手」算
- **顶栏「交还」图标悬停时闪字**：`ApplyStatus` 每秒轮询都重设一遍 ToolTip（先设成两个字的按钮文字，再覆盖成长说明），值来回跳导致悬停提示反复触发；标签状态不变时直接短路
- **点「接管」后按钮先长出文字再缩回**：`MarkTakeoverLocal` 调 `SetTakeoverLabel(paused)` 时没传 `iconOnly`，默认 false 把按钮临时改成带文字，下一秒轮询又收回图标——就是那一下闪。改成 `iconOnly` 传 null 就按当前设置算
- **顶栏「接管」按钮不跟「只显示图标」设置**：XAML 里的图标没有 `x:Name`，`ApplyButtonIcons()` 也漏了它，开「只显示图标」后它仍带文字、比其他按钮宽一倍
- **画面没连上时一直转圈**：`ConnectFailed` 现在会带出断开原因（比如子会话被别人占着、16 秒握手超时），可用「再试一次」；不再只显示「正在连接画面…」让人干等
- **观看模式挡住输入的原因查清了**：真正起作用的是 `_control.Enabled = false`——Windows 把 `WS_DISABLED` 传给 `UIMainClass → UIContainerClass → IHWindowClass`（Input Capture Window），键鼠消息到不了 RDP 客户端（UIA 实测两态 `enabled=True/False`）。原来额外设的 `EnableMouseInput` / `EnableKeyboardInput` 是只写属性（读回一律「不支持」），实测也没有任何差别，一并去掉；日志改成读控件 HWND 的真实 `IsWindowEnabled`
- **观看模式重启后显示只读、实际还能操作**：RDP 客户端连上时会把输入开关冲回默认，连接成功后要重新压一次；同时挡掉观看模式下误触发的「自动接管」
- **关那个登录报错框之前，先确认它真是「跨设备接续」的**：光凭标题里的中文提示就发 `WM_CLOSE` 会误伤——任何一个标题叫「Windows 无法访问指定设备」的框都可能被顺手关掉（比如 PowerShell 弹出的同类报错）。现在中文标题那条必须再核对窗口归属进程名含 `CrossDeviceResume` 才动手；标题里直接带 `CrossDeviceResume` 的那条本来就够特异，照旧直接认。同时校验 `PostMessage` 返回值，关不掉就写「发关闭消息失败（0x…）」，不再谎报成功
- **夜间验收脚本的 JSON 解析只吃 stdout**：以前把 stdout + stderr 一起喂 `ConvertFrom-Json`，只要 stderr 上有一句提示就解析失败、静默返回 `$null`，通宵跑表现为「判据莫名跳过」。现在 `Invoke-Cli` 分开交回 `Out` / `Err`，`Invoke-CliJson` 只解析 `Out`
- 夜间验收脚本只认 PowerShell 7+：删掉 5.1 的退路（那段本来就跑不到——脚本是 UTF-8 无 BOM + 大量中文，5.1 加载即报 85 个解析错误；即便补 BOM，5.1 也没有 `Kill(bool)` 重载，超时只能杀根进程）。头部加 `#Requires -Version 7.0`，版本不对直接报错退出

## [0.1.5] - 2026-12-05

### Added

- `lease`：座位租约。多个 agent 共用一个子会话时，先 `lease --ttl 120` 租到的才许动手，别人发输入类命令会被拒并回 `seat_busy`（带剩余秒数）；`--renew` 续期，`--release` 释放，`--status` 看谁在占。按调用方名字归属，同名即同一席位；没租约时行为与以前完全一致。CLI / MCP `agentdesk_lease` 两处入口
- `takeover` 交还时的变更摘要：接管开始记一份窗口标题快照，交还时再抓一次做差集，回执里给出「人工操作了几秒 + 新开了哪些窗口 / 关掉了哪些」，并提示 agent 接手前先看一眼当前状态，别按旧画面继续点

### Fixed

- 观看模式和人工接管拦输入命令时，`uia-set` / `wheel` / `shell` / `job run` / `job cancel` 之前漏在名单外（`uia-set` 能绕过人工接管改控件）。现在统一由一份「会不会真实动到座位」的名单判定，只读命令仍然全放行

## [0.1.4] - 2026-12-05

### Added

- `uia-set`：往控件里直接写值（`--value` / `--range` / `--toggle on|off` / `--expand` / `--collapse` / `--scroll-into-view`），走 UIA 模式，不抢焦点也不打字，写完 1.5 秒内回读校验；老式 Win32 对话框的「确定」只认 EN_CHANGE，写完会补一条通知把按钮点亮
- `ps` / `kill`：列子会话里的进程（pid、名字、会话号、内存、启动时间、是否受保护、窗口标题），按 pid 或名字结束；同名多个默认只结束内存最大的那个，`--all` 才全清；系统关键进程与 Agent 自身一律拒绝，explorer 要 `--force`
- CLI / MCP / HTTP 三处入口同步：`agentdesk_ps`、`agentdesk_kill`、`agentdesk_uia_set`；HTTP 短名 `/api/ps`、`/api/kill`、`/api/uia-set`
- `job`：后台作业 `run` / `list` / `output` / `cancel`。起完立刻返回作业号，不占命令通道（实测作业在跑时 `status` 0.08 秒返回）；输出留 Agent 内存靠 `--offset` 游标增量取，单作业上限 1 MB；`--timeout` 到点连子进程一起收；状态 `running` / `exited(退出码)` / `cancelled` / `timeout`
- `display`：读子会话分辨率、色深、刷新率、缩放百分比，`--reset` 回到 Agent 启动时的值
- CLI / MCP / HTTP 三处入口同步：`agentdesk_job_run`、`agentdesk_job_list`、`agentdesk_job_output`、`agentdesk_job_cancel`、`agentdesk_display`；HTTP 短名 `/api/job-run` 等五个

### Fixed

- `uia-click` 点「确定」这类按完就关窗口的按钮时，UIA 的 invoke 等不到回执会把 Agent 拖死（Host 8 秒后判定卡住并重启 Agent）：现在 2.5 秒没回执就返回，并说明「点击大概率已生效，别等回执」
- `uia-set` 写多行输入框时，控件自己在末尾补换行会让回读误判为「没写进去」：现在剥掉尾随换行再比，并在回执里注明
- `job` 的输出按系统 OEM 代码页解（`GetOEMCP()`，中文 Windows = 936）：之前按 UTF-8 解，`ping` / `ipconfig` 这类控制台程序的中文全是乱码

### Known

- `display --width/--height` 在子会话里改不动：RDP 虚拟屏只枚举得到一个模式，`ChangeDisplaySettingsEx` 返回成功但回读不变。写路径已改成拒绝并列出可用模式，不再报假成功。见 `docs/limitations.md` 第 14 条
- 多用户同时使用在客户端版 Windows 上做不到：从另一台机器 RDP 进来时认证能过（4624 type=10 + LSM 会话仲裁），但新会话进不了 Active，约 32 秒后被系统以原因代码 12 断开，console 用户不被接管。AgentDesk 自身是按用户隔离的，卡的是活动会话槽。见 `docs/limitations.md` 第 12 条

## [0.1.3] - 2026-12-04

### Fixed

- 高 DPI（150% / 200%）下主窗口按 100% 定的 1300×830 换算成物理像素会超出屏幕：标题栏被顶到屏幕外、底栏钻到任务栏下面。启动时按当前显示器工作区收一次（只收不放），尺寸和位置都居中在可见区域内
- 标题栏的最小化 / 最大化 / 关闭按钮补上无障碍名称（「最小化窗口」「最大化窗口」「关闭窗口」）和 AutomationId，读屏与 UIA 工具不再只念「按钮」；最大化之后同一个按钮自动改名为「还原窗口」，还原后再改回来
- `status` 里的 `agentRttMs` 空闲时不再恒为 `-1`：后台服务每 30 秒自己 ping 一次 Agent（会话在跑才探），探不到就保留上一次的值，不会让 `status` 卡在超时上
- 卸载时选了「同时删除运行数据」，删完不再留下一个空的安装目录
- 卸载提问的顺序：原来「要不要连运行数据一起删」弹在向导自己的「确定要卸载吗」前面，看着像是先问细节再问要不要卸。改成先确认卸载、进度页开始后再问，选「否」只删程序、保留日志与配置（静默卸载仍然不问、按保留处理）

## [0.1.2] - 2026-12-03

### Added

- 单 exe 安装器：`AgentDesk-0.1.2-setup.exe`（Inno Setup 7，x64）。双击、UAC 点「是」、确认目录即装完，不再需要解压和脚本。安装器请求管理员权限（后台服务本来就要提权），默认装到 `%LOCALAPPDATA%\AgentDesk`，自带三项可选：桌面快捷方式（默认勾）、开机自启（默认不勾）、注册到 Claude Code / Codex（默认不勾）。安装时先杀掉正在跑的控制台 / 后台服务 / Agent，覆盖升级不会卡在文件占用
- 安装器在装完后写 `bin\agentdesk-cli.cmd` / `bin\agentdesk-mcp.cmd` 两个转发脚本并把 `bin` 追加进用户 PATH（已存在则跳过，重复安装不会长出重复项），控制面板「程序和功能」里能看到条目
- 卸载：`unins000.exe` 关进程、删程序文件与快捷方式、清用户 PATH 里的 bin、删开机自启项；卸载时询问「要不要连运行数据（日志 / 抓屏 / 会话记录 / 界面配置）一起删」，默认保留；静默卸载按保留处理
- zip 便携版补上 `卸载.cmd` / `卸载.ps1`：读 `HKCU\Software\AgentDesk\InstallPath` 找回安装位置，杀进程、摘 PATH、删快捷方式与自启项，再按询问决定是否连日志一起删
- `tools/build-installer.ps1`：一条命令出安装包（publish 五个项目 → 暂存 → ISCC 编译 → 打印大小与 sha256），签名段预留 `AGENTDESK_SIGN_CERT` / `AGENTDESK_SIGN_PASSWORD`，没证书就跳过
- `tools/卸载.cmd`（zip 版入口，106 字节，CRLF）
- `installer/README.txt`（安装版说明）、`docs/README-portable.txt`（zip 版说明源文件）

### Changed

- `tools/setup.ps1` 装完后写 `HKCU\Software\AgentDesk\InstallPath`，让卸载器（以及将来的安装器）能找回安装位置
- README 的凭据一节按实测口径重写：弹不弹只看登录会话里有没有能复用给 localhost 的凭据

### Fixed

- `安装.cmd` 被存成裸 LF 导致双击一闪就退：全部转 CRLF，`.gitattributes` 追加 `*.cmd` / `*.bat` 强制 `eol=crlf`

### Added

- 单实例：`Local\AgentDesk.Console.Single` 互斥 + `Activate`/`Ack` 一对命名事件。第二个控制台起来时先敲门，老实例回话并把自己（最小化 / 收在托盘 / 被 Win32 藏起来都算）亮到前台，敲门的人立刻退出。互斥由独立的 `SingleOwner` 线程持有，不归 UI 线程——界面卡死时还要能把它交出去
- 界面心跳看门狗：轮询每转一圈给 `_uiBeat` 加一，后台线程每 2 秒只看这个数动没动。**不用 `Dispatcher.BeginInvoke` 探针**——实测界面线程挂起时它正握着 Dispatcher 的锁，探针连投递都堵住，看门狗跟着一起僵（第一版就栽在这）。心跳停 5 秒记一条警告，停满 60 秒自动重开一个自己；重开前先 `ReleaseForRestart` 让出互斥，重开后用 `TerminateProcess` 收掉自己（`Environment.Exit` 在界面线程被挂起时会一直等，老进程能拖到线程恢复才消失）
- 自动重开有防循环：`%LOCALAPPDATA%\AgentDesk\last-auto-restart.txt`，10 分钟内只重开一次，之后只记日志
- 自动重开会去掉 `--manual`：回来了直接接上会话，不再要人点一次「启动并连接」
- 画面体检：轮询里每秒检查「该显示画面但格子在 0 尺寸 / 被隐藏」的状态，连续 3 轮先重排（`InvalidateMeasure` + `UpdateSurfaceLayout` + `QueueSettle`），连续 8 轮还救不回来就把画面控件重建再连一次；另外每 60 秒落一条 `[体检] 状态/画面/窗口/格子/遮罩/内存/句柄` 快照，白屏再来时能对着时间点看
- 自绘界面兜底 OCR：`ocr`（`--window` / `--find` / `--out` / `--no-annotate`）用系统自带 `Windows.Media.Ocr`（简体中文语言包）认屏幕上的字，返回每行文本与**桌面坐标**，另出画框标注图；`find --text "登录" [--click]` 一步定位并点击，全程不猜坐标。CLI、MCP（`agentdesk_ocr` / `agentdesk_find_click`）、HTTP 三面同源
- Agent 项目 TFM 升到 `net8.0-windows10.0.19041.0` 以使用 WinRT OCR；`AgentDesk.Agent.exe` 输出目录随之带版本号，Host 的 `ResolveAgentPath` 改为按 `net8.0-windows*` 前缀取最新，避免改 TFM 后悄悄指向旧 exe（症状是新命令一直报"未知命令"）
- OCR 结果清洗：小于 8×6 的框、竖排细条（滚动条纹理误识别）直接丢弃；两个汉字之间的空格合并（"查 看" → "查看"）
- 同名窗口优先取前台那个；`find` 没命中且目标窗口不在前台时，回执直接提示"被挡住的地方认不到，先 window --action activate"
- `ocr` / `find` 支持 `--pid N`：播放器、编辑器这类标题跟着内容变的窗口（歌名、文件名）按进程认，比标题可靠；MCP 的同名参数一并透出
- OCR 近似匹配：一个字认错时（`免费` 认成 `免彗`、`文件` 认成 `文侔`）先精确找，找不到再逐字滑动比对退一步命中，回执明确写"没有一字不差的命中，认成「…」"，`matches[].approximate` / `confidence` 一并给调用方判断
- `agentdesk-cli`：给外部 agent 用的命令行入口（`src/AgentDesk.Cli`，产物 `agentdesk-cli.exe`）。子命令 `status` / `capture` / `click` / `move` / `wheel` / `type` / `key` / `windows` / `shell` / `start` / `logoff` / `shutdown` / `watch` / `block` / `env`，参数名与 IPC 命令一一对应
- CLI 的 `--client "名字"`（或环境变量 `AGENTDESK_CLIENT`）：外部 agent 自报家门，控制台顶部显示"谁在操作"
- 调用方自动识别（`ClientDetector`）：显式参数 → `AGENTDESK_CLIENT` → 环境变量指纹（`CLAUDECODE` / `CLAUDE_CODE_*` / `CODEX_*` / `CURSOR_*` / `CLINE_*` / `WINDSURF_*` / `TRAE_*` / `CODEBUDDY_*` / `AIDER_*` / `GEMINI_CLI` / `OPENCODE` / `KIRO_*`）→ 父进程链进程名（`claude` / `codex` / `Cursor` / `Windsurf` / `Trae` / `Qoder` / `Antigravity` / `CodeBuddy` / `Kiro` / `Aider` / `gemini` / `opencode` / `copilot`，`node`、`python`、`pwsh`、`Code.exe` 这类壳子跳过往上找）
- `agentdesk-cli whoami`：打印这次调用被认成谁、依据是什么（`--client` / `AGENTDESK_CLIENT` / 环境变量指纹 / 父进程链第 N 层）
- 准入：认不出调用方时，动手的命令直接不执行并返回退出码 `4`，提示三种署名方式；`--anonymous` 以"匿名调用方"身份放行。只读命令（`status` / `windows` / `env` / `whoami`）不需要署名
- `tools/install-cli.ps1`：`dotnet publish` 出单文件（约 210 KB），装到 `%LOCALAPPDATA%\AgentDesk\bin` 并写用户 PATH；`-Uninstall` 可完整摘掉
- `docs/CLI.md`：完整命令表、坐标语义、识别优先级、退出码与常见拒绝情况
- `docs/agent-skills/claude-code/SKILL.md`：给 Claude Code 的技能描述，复制到 `~/.claude/skills/agentdesk/` 就能用
- `CommandText`：命令名到人话的映射挪进 Core，控制台顶部与 CLI 的 `status` 共用一份文案
- `--json` 透出 Host 原始响应；退出码 0 成功 / 1 失败 / 2 用法错误 / 3 后台服务没运行
- `capture` 默认缩到 1280 宽（2560 原图一张五兆多，agent 看一眼用不上），`--max-width 0` 取原图
- `IpcClient.SendRaw`：命令行直接把 Host 的响应透出去，不做类型转换
- Host 新增只读命令白名单：`status` / `agentStatus` / `agentWindows` / `environment*` 不再更新"谁在操作"，避免外部 agent 查一次状态就把自己的名字冲掉

- 按钮统一动效（`Theme.xaml` 的 `AdAnimButton` / `AdAnimButtonAccent`）：悬停放大到 1.03 并透出强调色，按下压到 0.95、底色加深，松开回弹；标题栏、空状态卡、设置抽屉、自检面板、权限层、通用弹窗共用同一套
- 加载态转圈：`正在准备子会话` / `正在连接画面` 时，卡片图标位置换成淡底环 + 转动弧线（`OverlayBusy`），不再只是一句干等
- 感知层三件套：`agentdesk-cli uia` 导出 UIA 控件树（类型/名字/矩形/可用动作，整桌面 123 ms、单窗口 54 ms）；`wait` 按窗口出现、窗口消失、会话状态或画面稳定等待，条件满足立刻返回；`diff` 抓图并和基准逐像素比较，给出变化比例与变化矩形
- Agent 新增 `uia` 命令（`AgentOps.DumpUia`）：ControlView 遍历、深度/节点数上限、6 秒硬超时，控件中途消失按跳过处理；Agent 为拿 UIAutomationClient 打开 `UseWPF`（不建任何窗口）
- Host 新增 `agentUia` 转发，并列入只读白名单（查控件树不会把"谁在操作"改成调用方）
- 动作层六件套：`drag`（按下→分步移动→抬起，默认 24 步）、`doubleclick` / `rightclick`（`click --clicks` / `--button` 的短名字）、`clipboard`（读写子会话剪贴板）、`push`（把本机文件投进子会话可访问路径）、`shell --wait`（等退出，回退出码与 stdout/stderr）
- Agent 新增 `drag` / `clipboard-get` / `clipboard-set` 命令；`Click` 支持 `clicks` 次数（两次按下之间停 70 ms）；剪贴板走 Win32 `OpenClipboard` / `SetClipboardData`，被占用时重试 6 次
- Host 新增 `agentDrag` / `agentClipboardGet` / `agentClipboardSet` / `pushFile` 转发；拖拽与写剪贴板纳入观看模式拦截，拖拽/写剪贴板/投文件计入"最近动作"
- `CommandText` 补 `agentDrag`（正在拖拽）、`agentClipboardGet` / `Set`（正在读写剪贴板）、`pushFile`（正在投放文件）、`agentUia`（正在读控件树）
- 状态偏离正常时，返回里直接说清并给下一步，不再只回一句「失败」：坐标越界拒绝执行并给出桌面范围；点击/拖拽/滚动回执带上落点窗口名（点到桌面时明说"可能点空了"）；抓图全黑时提示可能没登录/锁屏/安全桌面（`brightness` 也进了 `data`）；`shell` 不带 `--wait` 也检测秒退，退出码非 0 直接判失败；`uia --window` 没匹配到时标注"已退回整个桌面"；观看模式拒绝时给出 `watch --off`；会话未就绪/已注销提示 `status` + `start`；`start` 在会话已在运行时回成功而不是报错
- 协作层：`takeover`（`--for 秒` / `--reason`）把控制权交给人工，到点自动交回，`--release` 立刻交回；接管期间 agent 的点击/拖拽/输入/写剪贴板被拒，回执带"还剩几秒自动交回（原因）"和交回命令；`status` 新增 `owner` / `ownerUntilUnixMs` / `ownerReason` / `queuedCommands`
- 审计日志：动作类命令落 `%LOCALAPPDATA%\AgentDesk\logs\audit.jsonl`（调用方、命令、参数、成功与否、消息、耗时；参数与消息各截 300 字并压成一行），4 MB 自动轮转到 `.1`；`agentdesk-cli audit [--tail N]` 按人话打印
- 危险动作准入（`DangerPolicy`）：`logoff`、`shutdown`、往 Windows/System/Program Files/启动目录投文件、`shell` 跑 `.ps1 .bat .cmd .vbs .js .hta .msi .reg`，默认拒绝并说明原因；确认要执行加 `--allow-dangerous`
- 对外三种形态：HTTP 环回口（`/api/<命令>`，随机令牌，`GET /` 返回自描述清单，短名自动映射到内部命令、`waitMs`/`sleep` 等参数自动归一）、MCP stdio 服务（`src/AgentDesk.Mcp`，19 个 `agentdesk_*` 工具，`initialize` 的 `instructions` 里写了坐标规则）、控制台「设置 → AI 接入」的提示词一键复制（粘贴即用，含 HTTP 地址与令牌）
- `agentdesk-cli prompt`：打印同一段接入说明；`tools/install-cli.ps1` 顺手把 `agentdesk-mcp.exe` 也装到 bin 目录
- 状态提示文案同时给出三种调用面的写法（`--allow-dangerous` / `allowDangerous:true`、`takeover --release` / `agentdesk_takeover release=true`），不再只教命令行- 输入类命令排队（`SemaphoreSlim`）：点击/拖拽/输入/按键/写剪贴板/投文件/启动程序串行执行，避免两串动作交错点出怪结果；等超过 15 秒回"前面还有 N 个操作在排队"，排队数进 `status`
- 异常消息里不再糊异常类名：参数错、状态错这类直接把说明文字给调用方（`ArgumentException: …` 前缀已去掉）
- `uia` 输出头部带上 `桌面 2560x1440（表里的 x,y 就是桌面像素，可直接给 click / drag）`，省得再被截图的缩放比例误导
- 画中画（`PipWindow`）：480×300 置顶无边框小窗，顶部按钮与控制中心菜单同一个开关；按住画面拖动、双击把主窗口叫回前台、× 只收起不退出会话，收起来时不抓帧；位置会记住，只有跑到屏幕外才归位右下
- 画中画底条按状态上色：绿=会话在跑（`名字 · 正在做什么`）、琥珀=不在跑或观看模式、蓝=人工接管（`还剩 N 秒交回`）、红=后台服务没响应
- 画中画画面走 Host 抓帧（`agentCapture`，640 宽 JPEG、550 ms 一帧，约 2 fps）——同一个子会话只允许一条 RDP 连接，主窗口占着，不能连第二条
- 画中画自己的抓帧不算进「谁在操作」，底条显示的是上一个真实动作
- 关主窗口时画中画一起退出；画中画被外部关掉后按钮状态跟着复位，再点能重开（此前会在已关闭窗口上 `Show()` 抛异常）
- `docs/PIP.md`：画中画的开关、操作、底条含义与「为什么比主窗口糊」
- 画中画改成专注模式：点「画中画」主界面整个隐藏、任务栏图标一起收掉，屏幕只剩小窗；回主界面靠小窗的「恢复」、× 或双击画面，三条路都走同一个动作
- 小窗悬停压一层暗色（约 48% 黑）并淡入右上角「恢复」按钮，鼠标离开淡出；遮罩不接鼠标事件，拖动照旧
- 去掉小窗尺寸档位，固定 480×300
- 从专注模式回主界面时重排画面几何并触发重绘，退出后画面照常刷新（实测无黑屏）
- 「启动并连接」点下去立刻有反应：卡片换成转圈 + 「正在启动桌面分身…」，按钮变「正在启动…」并禁用，等待期间连点不会再拉起第二个 Host；12 秒内 Host 没起来才退回提示
- 关主界面会先问一句：`取消` / `关闭控制台` / `保留，继续跑`（收进托盘，agent 的操作一步不打断）；没有会话在跑时不弹
- 弹窗入口支持多按钮：`ShowModalChoiceAsync` 返回被点中的按钮 Key，原 `ShowModalAsync` 改成它的两按钮包装
- 设置里新增「关闭程序」：每次问我 / 收进托盘 / 直接退出，存 `ui.json` 的 `closeAction`；有分身时按设置走，会话空着一律直接关
- 托盘常驻（`TrayIcon`）：控制台启动就挂一个通知区域图标，提示行跟随会话状态
- 单击托盘图标回主界面（专注模式下等于退出专注）；Win11 把图标收进「显示隐藏的图标」面板，单击那一下会先收面板，所以不用双击
- 托盘右键菜单走 WPF 深色样式（和控制中心同一套）：打开主界面 / 专注模式（小窗）/ 当前状态 / 退出 AgentDesk；菜单里的「退出」不再问，直接退
- 首次收进托盘弹一次气泡，告诉用户去 ∧ 里找图标
- 托盘菜单点外面就自己收掉：托盘菜单没有 parent 窗口，WPF 自带的「点别处关闭」不生效。菜单打开期间每 40 ms 看一次前台窗口和鼠标键，前台被别家拿走、或按着鼠标却不在菜单矩形里就收（不用全局鼠标钩子，钩子会拖慢整机鼠标）
- 托盘菜单位置按光标自己算（`AbsolutePoint` + 越界上翻），不再依赖主窗口做参照——主窗口收进托盘后 `MousePoint` 会偶尔把菜单甩到屏幕左上角
- 菜单里的状态行不再把抓帧（`agentCapture` / `capture`）说成「正在截屏」，按空闲显示
- `capture` 返回里带尺寸：`图 1280x720，桌面 2560x1440（缩放 0.5）`，并明说"图上坐标 ×2 才是 `--x/--y`"；`--json` 额外给 `width` / `height` / `desktopWidth` / `desktopHeight` / `scale`，MCP / HTTP 调用方不必自己猜缩放关系
- 点击/拖拽前先保焦点（`NativeInput.EnsureForegroundAt`）：`WindowFromPoint` + `GetAncestor(GA_ROOT)` 认出落点窗口，和前台不是同一个就 `AttachThreadInput` 后 `BringWindowToTop` + `SetForegroundWindow`，停 120 ms 再发键鼠。mmc 这类程序第一次点在非前台窗口上只会"激活窗口"，那次点击被吃掉，点菜单得点两次——现在一次就中
- **agent 自己拉起分身**：`start` 在没有可用会话时不再一口回绝，而是把请求挂进 `status.startRequestedAtUnixMs`；控制台轮询看到就等价于点一次「启动并连接」（注销过的状态会先重启 Host 再建会话），建好后自动清零。实测注销后 `agentdesk-cli start` → `ensure` 8.5 秒拿到就绪。子会话只能由带 mstscax 的控制台用 `ConnectToChildSession` 建，所以前提是控制台在跑（收在托盘里也算）；控制台完全没开时请求没人接，`status` 会一直停在旧状态
- `agentdesk-cli status` 的会话行改成「分身会话 32（Windows 会话号：…）」，先说清这是"这台机器上给分身单独开的那个登录会话"，不是进程号
- **永久管理员权限（设置 → 权限，默认关）**：勾上并保存会建一个登录触发的计划任务 `AgentDesk-Elevated`（`LogonTrigger` + `RunLevel=HighestAvailable` + `InteractiveToken`，动作是 `AgentDesk.exe --from-task`），之后开机登录即管理员，双击 exe、从托盘还原也走这条任务静默换成管理员身份重开（新进程带 `--from-task` 标记，旧进程退出），一次 UAC 都不弹；取消勾选并保存会把任务删掉。没管理员权限时勾选不硬来——弹「要先有管理员权限」，勾选退回关闭，绝不留"设置写着开、系统里没任务"的半开状态；建/删任务失败也一样退回并说明原因。不做 manifest `requireAdministrator`，那个是每次启动都弹 UAC
- 关机重启前无法直接验证"登录触发"，但任务定义可从 `schtasks /Query /TN AgentDesk-Elevated /XML` 直接核对；实测手动 `Run` 与双击启动两条路径都能静默提权（新进程拒绝普通权限结束，`desktop.log` 无"未提权"记录）

### Changed

- **设置里的解释全挪到悬停提示**：「省内存」「权限」「AI 接入」三节下面原来是常驻的说明段落，把抽屉撑得要滚好几屏。现在标题和选项上都挂悬停提示，一屏就能看完所有开关；文字一句没丢，只是要鼠标放上去才显示

- 标题栏左上角的应用图标放大到 30 px（原 16），标题字号 15，并按字形中线把标题上提 4 px，图标与文字的视觉中线对齐（TextBlock 按文本框居中会比图标低 4 px）

### Fixed

- **控制台没开时 `start` 假装成功**：`start` 原来不管有没有人接单都回"已请求控制台建一个分身"并写 `startRequestedAtUnixMs`，`ensure` 于是白等十几秒才失败。现在 Host 记住控制台最后一次轮询的时间（控制台每秒问一次 `status`），超过 5 秒没人问就回「控制台没在跑，这条请求没人接」并**不写**挂号字段，CLI 退出码 1；`ensure` 遇到这条直接收手，从 12 秒空转变成 0.1 秒报错。刚被控制台重启起来的 Host 还没被轮询过（时间戳是 0）时给 2.5 秒等第一轮，不会误报
- **在启动态重复 `start` 把 RDP 控件按 0 ms 重建，画面卡两分钟**：Host 侧遇到 `Enabling` / `Connecting` / `WaitingForSession` / `Ready` / `Launching` 直接回「会话正在启动中，别重复请求」，不再挂号；控制台侧再加两道闸——这些状态不接管、距上次建会话不到 5 秒不接管。实测连发 3 次 `start` 只建一次会话，`ensure` 8.5 秒就绪，`RDP 连接失败` 0 条（原来 20+ 条）
- **建会话时 `ensure` 误报「后台服务没在运行」**：重建会重启 Host，端点文件有一两秒空档，原来这一瞬间的连接失败直接算失败退出。现在 CLI 发命令前先等 1.6 秒（`ensure` 等 2.5 秒），`ensure` 循环里把"端点文件不在 / Host 未运行"当成"正在重启"继续等，连续 10 秒才判死
- **`--anonymous` 被父进程链指纹盖掉**：显式说了不署名、结果还是被认成 DeepSeek。现在 `--anonymous` 优先级最高（压过 `--client` 以外的一切自动识别），`whoami` 也照这个口径回答
- **`type` 在窗口不在前台时"静默成功"**：原来不管字落到哪儿都回「已输入文本」。现在回执带落点——正常是「已输入 4 个字符 → 「控制面板」」，前台是桌面/没有焦点窗口时明说「大概率一个字都没进去，先 `window --action activate`」，不再让 agent 以为自己写进去了
- **顶栏那行字太长，把右边五个按钮挤到窗口外**：标题栏中间原本是一条不限宽的文字，碰上「被拒：注销会话（19 秒前，注销会把子会话立刻关掉：里面所有窗口、没保存的文件、agent 手上的上下文全没了。）」这种长句，会一路顶到窗口右侧，按钮被压住甚至挤出窗口。现在拆成两层：顶栏只留「DeepSeek · 被拒：注销会话（1 秒前）」，被拒的完整原因挪到悬停提示里；文字加 `MaxWidth` + 省略号，并按窗口宽度实时收放（1300 宽给 340 px，900 宽收到 96 px），按钮区宽度不再被文字抢走
- **计划任务建不起来（做「永久管理员权限」时踩的三个连环坑）**：① `Triggers.Create(1)` 是 `TASK_TRIGGER_TIME`（只在某天某时跑一次），登录触发是 `9`，写错就成了"一次性任务"，开机根本不触发；② 登录触发器不给 `StartBoundary` 会报 `(10,8):StartBoundary` 注册失败，补今天零点；③ `ILogonTrigger.UserId` 在 23H2 上晚绑定写不进去（`'System.__ComObject' does not contain a definition for 'UserId'`），改成写不进去就放过（任务主体仍是当前用户，功能不受影响）并记一行日志，不再让整次安装失败
- **控制中心点了「注销会话」就一直转圈**：两个叠在一起的原因。① `logoff` 被危险动作准入拦下（`DangerPolicy` 把掀会话归在危险档），控制台发请求时没带 `allowDangerous`，于是 Host 每次都回「拒绝」，一段代码都没执行；② 顶栏那句「正在注销会话」读的是"最近一条命令名"，被拒之后这条命令还挂在那儿，看上去就像永远不会结束。现在确认框里点过「注销」就等于显式同意，控制台带上 `allowDangerous` 发请求；`Logoff()` 只发注销请求、自己 200 ms 轮询最多 15 秒（`WTSLogoffSession(wait:true)` 碰上不肯退的程序要等几十秒，期间状态不翻转，画面就一直"正在连接"），超时也按已注销处理并在日志写明；注销期间控制台不再抢连画面。实测点完 1 秒内翻成「已注销」，卡片当场换成「桌面分身已注销」，会话号显示「无」
- **被拒的命令仍显示「正在注销会话」（顶栏说实话）**：`status` 新增 `lastRefusal` / `lastRefusalAtUnixMs` / `lastRefusalReason`，顶栏对更新的拒绝记录改说「被拒：注销会话（3 秒前，注销会把子会话立刻关掉…）」，不再假装后台正忙
- **换成 DeepSeek 之后控制台顶部还挂着旧名字**：① `ClientDetector` 原来把环境变量 `AGENTDESK_CLIENT` 放在最高优先级，测试时写死的「验证Agent」把真实调用方盖掉了——现在改成 `--client` > 环境变量指纹 > 父进程链 > `AGENTDESK_CLIENT`（只作兜底，`Source` 里会写明"没采用环境变量 AGENTDESK_CLIENT=「X」"），并补 `DEEPSEEK_*` / `CODEX_CLI` / `QWEN_CODE` / `IFLOW_*` 指纹与 `deepseek*` / `qwen` 进程名；② Host 原来对只读命令（`status` / `windows` / `ocr` / `capture` / `uia`…）**不记调用方名字**，agent 只看不点就永远显示「AgentDesk Agent」——现在只读命令也记（控制台自己发的不记）。实测 `DEEPSEEK_CLI_ROOT` 在场时顶栏显示「DeepSeek · 正在查窗口」
- **Agent 进程被结束/崩溃后不会自愈**：原来只有"命令超时"会触发重拉，掉线时命令是立刻失败，永远等不到超时，`status` 还照旧显示"Agent 运行中"。现在 `status` 轮询时发现"会话 Running 但 Agent 没连上"就在会话里补拉一次（失败歇 30 秒再试，不连环重启），转发命令遇到"没连进来 / 连接已断开"也会顺手重拉并在回执里说明"这条命令没有执行"。实测强杀 Agent 三次，1.4 秒内自动连回、随后 `windows` 正常
- **截图目录无限增长**：截图/OCR 每次落一张 PNG 且从不清理（实测 120 条命令涨 100 张、190 MB）。现在每写 10 张扫一次目录，收到最近 190 张（给下一批留余量，目录里任何时候不超过 200 张）且总量 300 MB 内，超出从最旧的删；实测 543 个 / 190 MB → 206 个 / 8 MB
- **`find --click` 点错位置（点「文件」却点开「编辑」）**：菜单栏「文件 编辑 查看」常被 OCR 并成一行，原来取整行中点，落在第二个菜单项上。命中粒度下沉到词：`OcrText` 带上 `line.Words` 的逐词矩形，按去空格后的字符序列定位子串，取命中字符覆盖的词框并集当点击框；回执新增 `matched`（真正对上的那几个字，`text` 仍是整行），命中的坐标/宽高也改成子框。实测控制台菜单「文件」：整行 x=2 宽 173，命中框 x=26 宽 24，点下去弹出的是「文件」菜单
- **目标窗口不在前台时 `find` 只字不提、`find --click` 照样点**：抓到的像素其实属于压着它的窗口，点下去会落到别人身上。现在命中时也把「⚠ 目标窗口不在前台」放在回执**首行**；`find --click` 增加前台守卫——不在前台就拒点并给三条出路，`--auto-activate` 先 `window --action activate` 再重认一遍重点（MCP 的 `agentdesk_find_click` 对应 `autoActivate`），`--force` 才在当前位置硬点

### Added（历史阶段）
- P0 骨架：`Core` / `Session` / `Host` / `Agent` / `App` 五层结构
- 子会话 API 封装：`WTSEnableChildSessions`、`WTSGetChildSessionId`、`WTSLogoffSession`
- 计划任务拉起器：`RunEx` + `TASK_RUN_USE_SESSION_ID`，含拉起后进程存活回查
- RDP 控件宿主：`MsRdpClient10`（CLSID `A0C63C30-...`）+ `ConnectToChildSession`
- 约束校验：子会话尺寸必须等于主屏分辨率
- 环回 TCP + 令牌的命令通道（`host.endpoint` 端点文件发现，退出即删）
- Agent 通道：Agent 反向连 Host，握手校验令牌，Host 侧 `agent*` 命令转发
- Agent 的"手和眼"：会话内整屏 `BitBlt` 抓图、`EnumWindows` 枚举窗口、`SendInput` 移动/点击/文本/组合键、`CreateProcess` 启动程序
- WinUI 3 控制台：自绘标题栏 + 黑底画面 + 居中状态卡，Fluent 主题资源与 Mica 背景
- 实时预览：0.5 s 轮询 `agentCapture`，两张 PNG 交替覆盖，状态栏显示帧号 / 单帧耗时 / 体积
- 画面点击控制：窗口坐标按 `Uniform` 缩放反算回虚拟屏坐标，左键与右键分别下发
- 观看模式：Host 拦截输入类命令并关掉子会话输入窗口，界面显示"输入已屏蔽"徽标
- 控制中心：窗口置顶、小窗模式、画面填充、发送 Win+D / Win+Tab、打开截图目录
- `tools/Invoke-AgentDesk.ps1`：普通权限可用的 IPC 手工客户端
- 残留子会话分类：启动前读 `WTSQuerySessionInformation(WTSConnectState)` 与 `WTSEnumerateProcesses(1)`，认出 BetterGI 桌面分身就拒绝启动而不是注销它
- `ResidualSessionPolicy` 纯函数（归属判断与提示文案）+ `tests/AgentDesk.Tests`（xUnit 8 项），CI 增加 `dotnet test`
- 环境自检：`EnvironmentProbe` 检查 8 项（管理员权限、Child Session 接口、子会话能力、TermService、`fDenyTSConnections`、系统版本、子会话占用、Windows Hello 配置），IPC 新增 `environment` / `environmentFix`
- 控制台「环境自检」面板：三档颜色 + 一屏清单 + 修复项内联「修复」链接
- 控制台「启动后台服务（管理员）」：`ShellExecute runas` 拉起 Host，并在 UAC 提示文案里写明会弹一次授权
- `AgentDesk.Surface`：独立无边框顶层窗口宿主 `MsRdpClient10`，画面由 RDP 解码绘制后贴在控制台画面区，零抓屏零传图
- 控制台 ↔ 画面进程遥控：`WM_APP_BOUNDS`（位置/尺寸）、`WM_APP_VISIBLE`（显隐），配合 `SetWindowRgn` 16 px 圆角对齐
- 画面窗口自己接管鼠标：给控件及其子窗口挂 `WNDPROC`，换算成子会话坐标后经 IPC 注入（跨进程 `WS_EX_TRANSPARENT` / `HTTRANSPARENT` 都不生效，只能自己接）
- 画中画模式：控制台自动收起，画面变成屏幕上一扇独立的置顶小窗（默认右下角 512×288）；鼠标移到画面上会压上一层 58% 的暗色遮罩并浮出右上角「恢复原样」（自绘、无系统白边和高光），移开自动消失；拖画面换位置、贴边拖改大小（宽 480–1600，恒定 16:9，贴边时光标变双箭头，四角有把手记号）；窗内鼠标键盘只用来搬窗口，一个事件都不进子会话
- 画中画改大小的手感重做：被抓的那条边精确跟手、对边钉住，另一个方向自动居中（以前拖上边时窗口反而往下长，像绕对角缩放）；拖的时候小窗变成全黑面板并在中间显示当前尺寸，松手才把最终尺寸一次落地——RDP 控件按新尺寸重拉伸 2560×1440 的画面跟不上鼠标，不再让画面"慢慢放大缩小"
- 彻底根治缩放卡顿：拖拽全程把画面控件尺寸钉住（临时摘掉 `Dock`），松手才铺满一次，一次拖拽只发生 1 次重拉伸；松手后画面不再继续慢慢补（实测 0.3s 与 1.2s 两帧像素差 0）
- 画中画状态层：小窗角上一个小胶囊，左边状态点（工作中绿 / 待命灰）、右边一行字，直接显示 agent 在分身里的动态（`分身 · 工作中 · agentClick · 3 秒前` / `分身 · 待命 · 上次 agentClick · 36 秒前` / `分身 · 空闲`）。胶囊 `WS_EX_TRANSPARENT`，鼠标穿过它照样能拖边、搬窗口，悬停时长按遮罩和「恢复原样」仍然浮在它上面
- 状态层设置：控制中心菜单「画中画状态层（agent 动态）」开关、「状态层位置：左上 / 左下」，改成 `%LOCALAPPDATA%\AgentDesk\ui.json` 持久化，重开控制台自动带上
- `StatusDto` 加四个结构化字段（`lastCommand` / `lastCommandAtUnixMs` / `lastAction` / `lastActionAtUnixMs`）：Host 在内存里记"最近命令"与"最近可见动作"，高频的 `agentMove` / `agentWheel` 也算进来（它们照旧不落日志）。状态层不再读 `host.log` 尾巴，改问 `status`
- 状态层文案定型：`分身 · 正在点击 · 刚刚` / `分身 · 工作中 · 14 秒前` / `分身 · 待命 · 上次点击 · 53 秒前` / `分身 · 空闲`；命令名翻成中文（点击、输入文字、按键、移动鼠标、滚动、截屏、启动程序…），**不放坐标**；2 秒内统一显示"刚刚"
- 控制台改 `requireAdministrator`：双击即由系统弹提权确认，拒绝就不启动；`App.OnLaunched` 另有一道兜底检查，弹提示说明"为什么要管理员、怎么启动"后退出，一个窗口都不建
- Host 改由已提权的控制台直接 `Process.Start` 拉起（不再走 `runas`），全程只弹这一次 UAC
- `WM_APP_BADGE`（0x8005）遥控：控制台 → 画面进程下发 bit0 显示 / bit1 左下
- 拖边框缩小的下限（`WM_GETMINMAXINFO`，900×620 DIP），避免标题栏按钮被挤到互相压住
- `InputForwarder`：画面进程侧一条长连接 + 后台线程发送，移动指令只保留最新一条（旧的没价值，链路慢也不堆积）
- 关窗守卫：点控制台 X 时先问 `status`，子会话还活着就不让静默退出——弹框讲清"断开不等于注销、NTUSER.DAT 会被占住、下次登录 explorer.exe 起不来"，三选一（注销子会话并退出 / 仍然直接退出 / 取消）。会话已经没了就直接退，不打扰
- `ChildSessionMarker`：Host 建出子会话时把会话号写到 `%LOCALAPPDATA%\AgentDesk\child.session`，注销或会话消失时删掉。后台服务已经不在时，控制台靠它认领"这是我们的会话"，再配合 WTS 枚举确认还活着才提示；别的会话（比如 GameViewer 断开留下的桌面）不去惊动

- 按钮统一动效（`Theme.xaml` 的 `AdAnimButton` / `AdAnimButtonAccent`）：悬停放大到 1.03 并透出强调色，按下压到 0.95、底色加深，松开回弹；标题栏、空状态卡、设置抽屉、自检面板、权限层、通用弹窗共用同一套
- 加载态转圈：`正在准备子会话` / `正在连接画面` 时，卡片图标位置换成淡底环 + 转动弧线（`OverlayBusy`），不再只是一句干等
- 感知层三件套：`agentdesk-cli uia` 导出 UIA 控件树（类型/名字/矩形/可用动作，整桌面 123 ms、单窗口 54 ms）；`wait` 按窗口出现、窗口消失、会话状态或画面稳定等待，条件满足立刻返回；`diff` 抓图并和基准逐像素比较，给出变化比例与变化矩形
- Agent 新增 `uia` 命令（`AgentOps.DumpUia`）：ControlView 遍历、深度/节点数上限、6 秒硬超时，控件中途消失按跳过处理；Agent 为拿 UIAutomationClient 打开 `UseWPF`（不建任何窗口）
- Host 新增 `agentUia` 转发，并列入只读白名单（查控件树不会把"谁在操作"改成调用方）
- 设置新增「省内存」分组：`ReleaseSurfaceOnTray`（收进托盘 60 秒后释放画面控件，默认关）。会话连着 Private 412 MB，托盘待满一分钟释放后 306 MB；从托盘回来自动重建重连，约 1 秒。同组注明「会话分辨率降到 1280×720 还能再省 70 MB」，不藏着调优办法
- 关闭行为「退出并注销分身」：点 X 时如果选它，先注销子会话再关控制台，不留后台进程
- 提权重启带 `--manual`：新进程起来先停在「等你点启动」，不自己接管会话；agent 自己动手了（Host 收到命令）才放行

- 给 agent 用的一层"更准的手和眼"，一次补齐 12 项：
  - `click --verify [--verify-ms 1500]`：点完盯住画面（64×36 灰度指纹比对），回"300 ms 内变了 2.7%，点生效了"或"1200 ms 没动，可能没点中/被挡/按钮是灰的"
  - `wait --uia "保存" [--automation-id id] [--gone]`：等控件出现或消失，Agent 内部轮询，命中即返回（实测"新建"菜单 92 ms）
  - `uia-click --name "文件" [--automation-id] [--window] [--type] [--index] [--action auto|invoke|toggle|select|expand|collapse|click]`：按控件自己的模式点，不依赖坐标；不支持模式才退回点中心
  - `ensure [--timeout 40]`：幂等就绪检查（Host 在跑、会话在、Agent 已连），已就绪 0 秒返回
  - `pull --from … --to …`：把子会话里的文件取回本机，默认落到「下载」，系统目录需要 `--allow-dangerous`
  - `capture --rect "x,y,w,h"`：只截一块（实测 800×500 输出就是 800×500）；`annotated` / `capture --annotated`：在图上给可操作控件画红框编号，同时回一份带桌面坐标的清单（窄按钮的编号单双号上下错开，不再挤成一团）
  - `type --secret`：正文不进 `audit.jsonl`/`host.log`，审计里只留 `***（13 字符，未入日志）`
  - `window --title … --action activate|maximize|minimize|restore|close|move`：切前台、最大化、最小化、还原、关闭、移动
  - `record --out task.json` / `replay --in task.json`：从标准输入录一串命令并逐条执行，回放时按序重跑（遇错停，`--continue-on-error` 跑完）
  - `keep-awake [--for 600] | --off`：`SetThreadExecutionState` 保持唤醒，可定时自动恢复
  - `watchdog [--idle 180] | --off`：agent 静默但画面仍在变 → 自动把控制权交回人 120 秒并记审计（实测静默 75 秒触发，状态行显示原因）
  - `status` 增加性能行：Host 占用 MB、Agent 往返 ms、上一条命令 ms、看门狗状态
  这 12 项同时挂到 IPC（`agentUiaClick` / `agentWaitUia` / `agentCaptureAnnotated` / `agentWindow` / `agentKeepAwake` / `pullFile` / `watchdog`）、HTTP `/api/<命令>` 与 MCP 工具（`agentdesk_uia_click` / `agentdesk_wait_uia` / `agentdesk_pull_file` / `agentdesk_window` / `agentdesk_keep_awake` / `agentdesk_watchdog` / `agentdesk_annotated` / `agentdesk_capture_rect`）

### Changed

- 鼠标事件不再在窗口过程里同步建连：旧实现每条移动都 `new TcpClient()` + 等回执，把 RDP 绘制线程一起卡住
- `IpcClient.IsHostRunning` 先查本机监听表再决定连不连：`TcpClient.Connect` 到没人监听的环回端口要等一次 SYN 超时（实测 2047 ms），而控制台一秒轮询一次、点启动时还要同步探一次。改成查表后同一次探测 2 ms
- 点「启动并连接」全程不再阻塞 UI 线程：先 `UpdateLayout` + 让出一帧、等 140 ms 让转圈转起来，再建 RDP 控件（实测 49~52 ms）；`StartHostAsync` 里探端点、翻目录找 exe、Shell 拉起进程全部丢线程池（探测 2 ms / 找文件 0~1 ms / 拉起 35 ms）。点击到出首帧 145 ms，1.9 s 连上画面
- 没提权时不再一打开就弹权限层、也不再整块换成「缺少管理员权限」的卡：界面照常显示空状态卡，点「启动并连接」才弹权限说明（连同 UAC 也推迟到用户点「以管理员身份启动」）
- 卡片的诊断行读缓存的后台服务状态（`_hostOnline`），不在 UI 线程上再探一次端点
- IPC 服务端从"一条连接一条命令"改为"一条连接连续多条命令"，并支持 `noReply`（高频输入不回执，省掉发送端读缓冲和一趟往返）
- 高频输入命令（`agentMove` / `agentWheel`）不再逐条落 host.log，避免同步文件写成为瓶颈

### Removed

- 「16 位色深」「关闭远端壁纸和主题」两个省内存开关：实测对本地子会话的 mstscax 画面缓冲几乎没影响（32 位 406.5 MB vs 16 位 401.8 MB；`PerformanceFlags=0x2F` 设上并读回 47，子会话壁纸照画），不做成按了没用的开关
- 抓帧预览链路（`CaptureOnceAsync` / 交替覆盖两张图 / 帧号与帧耗时统计）——画面改由 RDP 原生渲染

### Fixed

- 控制台显示的不是实际 agent 的名字（例如该显示 Trae 却显示"验证Agent"）：提示词里写死了 `--client "验证Agent"`，显式署名又优先于自动识别。提示词改成"先 whoami、认不出才署名"，并让 CLI / MCP 共用同一个识别器（MCP 不再一律显示"MCP 客户端"）；进程名支持品牌前缀匹配（Trae / Trae CN / TraeHelper 都算 Trae）
- 不带参数的动手指令（`start` / `logoff` / `shutdown`）会抛 `InvalidOperationException: requires an element of type 'Object'`：IPC 把"没有参数"传成 JSON `null`，审计序列化时在 `null` 上调 `TryGetProperty`。Dispatch 入口统一把 `null` 归一化成 `Undefined`，`SanitizedArguments` 同步兜底
- `ensure` 在会话未就绪时连带报同一个异常：根因同上，现在回执是"会话当前是 LoggedOff，没法在这里重建 + 下一步怎么做"
- `push` 在源文件被记事本/预览器占用时直接 `IOException`：改为 `FileShare.ReadWrite | Delete` 共享读复制，失败时给出可操作的说明
- `window` 按标题找到多个同名窗口时动错对象：现在优先当前前台那个，回执带上 `handle=0x…` 与"同标题有 N 个"，要精确就 `--handle`
- `watchdog` 触发后每 5 秒重复交回、重复写审计（`--idle 15` 却在 35 秒才开始、之后一直续期）：触发后加 120 秒冷却，实测 15 秒命中且只记 1 条
- 标注图拍完却没有红框：`new Bitmap(路径)` 会锁住文件，再 `Save` 回同一路径必失败。改成先读进内存再画
- `click --verify` 的 `verifyMs` 和 `capture --rect` 的 `rect` 在 Host 转发时被丢掉（命令收不到参数，看起来像"开关没生效"）
- 子会话在 Host 不知情时被注销，状态却一直显示 Running：Host 每 3 s 健康检查，失联即回落 `Failed`
- 点了「启动后台服务」后卡片一直停在"后台服务未运行"：改为每 2 s 轮询，`Running` + Agent 已连入才开预览
- 会话刚建、Agent 还没连入时抓帧失败会把预览直接停掉：改为连续失败 8 次才收手
- Host 中途消失后界面仍停在最后一帧：抓帧发现 Host 不在就切回"后台服务未运行"，露出启动按钮
- 会话处于 `Disconnected`（进程还在、画面和输入都没了）时仍报 `Running`：健康检查补 `Disconnected` / `Down` 判定
- 孤儿会话被当成"没有残留"：断开状态的旧会话同样占着每用户唯一名额，现在先识别状态与进程再决定注销
- Agent 通道写失败后仍对外宣称"已连入"：写异常即判定断线并清理连接
- 手动操作的提示被帧率统计每 0.5 s 覆盖：动作反馈改到独立的提示行
- 预览每帧新建 3 MB PNG：改为固定两文件交替覆盖
- 新会话刚建立时 `RunEx` 返回 `E_INVALIDARG`：改为等待会话内出现 shell 后再拉起，并重试
- 拉起"假成功"：`RunEx` 返回成功但目标进程未启动，改为回查进程存在
- RDP 控件的 `Connected` 是 VT_I4 不是 VT_BOOL，按布尔判断会永远等待超时
- `SmartSizing` 属于 `AdvancedSettings*`，设在控件本身会报 `DISP_E_UNKNOWNNAME`；改为逐项 try/catch + `AdvancedSettings7 → 2` 回退
- 提权进程的命名管道挡住普通权限客户端（`Access to the path is denied`），IPC 改为环回 TCP + 令牌
- `ShellExecuteEx` 在子会话内抛 `Operation is not valid due to the current state of the object`，启动程序改用 `CreateProcess`

## [0.1.1] - 2026-12-03

0.1.0 的安装包在干净机上"双击安装.cmd 一闪就退"，属于发布级缺陷，单独发一版修掉。

### Fixed

- **`安装.cmd` 换行符**：文件被存成裸 LF（19 个 LF、0 个 CRLF），而 `cmd.exe` 在 CP936 下按行解析会错断，日志里留下 `'ho' 不是内部或外部命令` 之类的残骸，脚本半路死掉，`Start-Process -Verb RunAs` 根本没执行到——用户看到的就是双击一闪、什么都不发生。已把全部 LF 转成 CRLF，并在 `.gitattributes` 里锁死 `*.cmd eol=crlf`，避免下次提交又被 normalize 回 LF
- **README 的凭据说明写错了**：原文称"带密码的本地账户每次启动控制台都会弹一次"，实测证伪。VM（自动登录 + 带密码本地账户）连续重启两次、连跑三组对照（不注入 / 注入正确密码 / 注入错误密码）全部零弹框，错误密码也照样连上——说明走的是当前登录会话的隐式凭据，密码压根没参与认证。改为按登录方式分类的准确说法：密码登录或自动登录、无密码账户通常不弹；PIN / Windows Hello / 智能卡登录、账户不一致、改过密码、微软账户拼法不对才会弹。同时删掉"记住密码"的暗示：凭据框是系统对话框，没有"记住我"，我们也不保存密码
- **包内 `README.txt` 补一条故障说明**：安装窗口默认开着"快速编辑"，鼠标点进窗口会进入选择模式，此时回车只复制选中内容、不提交，看起来像"按回车没反应"。按 Esc 退出选择模式再回车即可

## [0.6.1] - 2026-12-01

空状态卡片与环境收尾：BetterGI 式信息卡、应用图标、状态行分工、权限提示搬进窗口。

### Added

- 空状态改成 BetterGI 式信息卡：圆底图标 + 状态点标题 + 说明 + 诊断框（RDP / 会话 / 状态·后台服务）+ 主按钮与「环境自检」文字按钮 + 两行脚注；尚未启动、已注销、正在准备、正在连接、启动失败五种状态各有文案与按钮
- 卡片图标换成程序自己的应用图标（`Assets/AgentDesk-256.png`，72 px，`HighQuality`）
- 顶部状态行改讲"谁在操作"：`Claude Code · 正在点击（3 秒前）` / `AgentDesk Agent · 空闲` / `没有 Agent 在操作`；右下角保留连接层信息 `后台服务在线 · 会话 4 · Agent 运行中`
- IPC 请求体新增可选 `client` 字段；Host 记录最近一个非控制台调用方（`StatusDto.clientName` / `clientAtUnixMs`），控制台每秒的 `status` 轮询不会把它冲掉
- 主窗口内权限层：没有管理员令牌时在窗口里弹一次说明（遮罩 + 盾牌 + 「先看看界面」/「以管理员身份启动」），收起后画面区保留常驻权限卡，随时能再点
- 应用图标资源：`Assets/AgentDesk.ico`（16–256 七档）+ `AgentDesk-48.png` / `AgentDesk-256.png`，标题栏用 16 px 自绘图标层
- 全局统一弹窗：注销确认、异常提示等所有对话框改走同一个模态层（遮罩 + 圆底图标 + 标题 + 正文 + 右对齐按钮），与权限层同一套尺寸与间距；`ShowModalAsync(title, body, primary, secondary, icon)` 返回 `Task<bool>`，调用方 `await` 后再继续
- 弹窗期间强制隐藏 RDP 控件：它是独立 HWND、永远画在 WPF 之上，之前会把遮罩和卡片整块盖住

- 按钮统一动效（`Theme.xaml` 的 `AdAnimButton` / `AdAnimButtonAccent`）：悬停放大到 1.03 并透出强调色，按下压到 0.95、底色加深，松开回弹；标题栏、空状态卡、设置抽屉、自检面板、权限层、通用弹窗共用同一套
- 加载态转圈：`正在准备子会话` / `正在连接画面` 时，卡片图标位置换成淡底环 + 转动弧线（`OverlayBusy`），不再只是一句干等
- 感知层三件套：`agentdesk-cli uia` 导出 UIA 控件树（类型/名字/矩形/可用动作，整桌面 123 ms、单窗口 54 ms）；`wait` 按窗口出现、窗口消失、会话状态或画面稳定等待，条件满足立刻返回；`diff` 抓图并和基准逐像素比较，给出变化比例与变化矩形
- Agent 新增 `uia` 命令（`AgentOps.DumpUia`）：ControlView 遍历、深度/节点数上限、6 秒硬超时，控件中途消失按跳过处理；Agent 为拿 UIAutomationClient 打开 `UseWPF`（不建任何窗口）
- Host 新增 `agentUia` 转发，并列入只读白名单（查控件树不会把"谁在操作"改成调用方）
### Changed

- 初始启动不再自动拉起后台服务：停在「桌面分身尚未启动」等用户点「启动并连接」（建会话约 4–5 秒，不该背着人做）；实测静置 45 秒 Host 进程数为 0
- 注销后的卡片标题改为「桌面分身已注销」，按钮仍是「重新开一个分身」
- 权限说明从"启动前挡一扇窗"改成"主窗口内提示"：有令牌的人一次都不用多点

### Removed

- `ElevationWindow`（独立的权限说明窗）：提示搬进主窗口，不再先开一扇窗挡在前面

### Fixed

- 手动注销后卡片仍显示"正在准备子会话"：`ApplyStatus` 补 `LoggedOff` 分支，且点击注销成功后当场换卡，不等下一次轮询
- 「重新开一个分身」卡在 `Connecting` 超过 40 秒：客户端 `live` 状态补上 `Connecting`，不再和 Host 互相等 120 秒
- 底部状态栏文案粘住（注销后仍写"画面已连通"）：改为随状态同步
- 任务栏图标比相邻应用小一圈：删掉 `Window.Icon`（WPF 会取 ico 第一帧 16 px），改由 exe 资源决定；ico 各尺寸改为接近满幅
- 注销后的诊断框自相矛盾（写着"RDP 已连接 · 会话 9"）：注销分支改为直接写实际状态，并当场同步状态栏文案
- 注销再重建后画面被放大裁切、边缘冒出滚动条：注销时销毁旧 RDP 控件、重建时新建实例，不再复用上一轮的 zoom / 分辨率 / 尺寸状态

## [0.6.0] - 2026-12-01

控制台收口：画面内嵌、自适应缩放、设置抽屉即时化。

### Added

- 启动权限说明窗：清单从 `requireAdministrator` 改成 `asInvoker`，先由程序自己说明"为什么要管理员"，用户点「以管理员身份启动」才 `runas` 自己；UAC 上取消就什么都不创建（不建子会话、不开主界面），并就地提示原因
- 画面自适应缩放（默认开）：会话分辨率钉住不动，窗口放大缩小交给 RDP 客户端（`EnableZoom` + `SmartSizing`），拖边框即时跟手，不再每拉一次都重排子会话桌面
- 会话分辨率档位（跟着窗口走 / 1280×720 / 1600×900 / 1920×1080 / 2560×1440），选固定档后会话钉死在该尺寸
- 「固定比例」与「铺满可用区域」：锁比例 = 等比不变形；铺满 = 盖满整块区域、比例对不上就裁边（关掉固定比例则是拉伸）
- 工具栏「只显示图标」：按钮收成 34×32 只留图标，文字挪进悬停提示，与「显示图标」联动（关掉图标时该项自动失效）
- 设置面板说明文字全部改为悬停提示（320 ms 弹出、停留 30 s、自动换行），面板一屏放下不用滚动
- 画面相关项加了固定无障碍名称（观看模式切换 / 预览暂停 / 抓一帧 / 控制中心），UIA 与自动化测试可按名定位
- `AgentDesk.Desktop` 加入解决方案，`dotnet build AgentDesk.sln` 现在覆盖控制台

- 按钮统一动效（`Theme.xaml` 的 `AdAnimButton` / `AdAnimButtonAccent`）：悬停放大到 1.03 并透出强调色，按下压到 0.95、底色加深，松开回弹；标题栏、空状态卡、设置抽屉、自检面板、权限层、通用弹窗共用同一套
- 加载态转圈：`正在准备子会话` / `正在连接画面` 时，卡片图标位置换成淡底环 + 转动弧线（`OverlayBusy`），不再只是一句干等
- 感知层三件套：`agentdesk-cli uia` 导出 UIA 控件树（类型/名字/矩形/可用动作，整桌面 123 ms、单窗口 54 ms）；`wait` 按窗口出现、窗口消失、会话状态或画面稳定等待，条件满足立刻返回；`diff` 抓图并和基准逐像素比较，给出变化比例与变化矩形
- Agent 新增 `uia` 命令（`AgentOps.DumpUia`）：ControlView 遍历、深度/节点数上限、6 秒硬超时，控件中途消失按跳过处理；Agent 为拿 UIAutomationClient 打开 `UseWPF`（不建任何窗口）
- Host 新增 `agentUia` 转发，并列入只读白名单（查控件树不会把"谁在操作"改成调用方）
### Changed

- 状态层徽标从画面左下角挪到状态栏右侧：它原本浮在 RDP 的 HWND 之上、被永久遮住，开关等于无效
- 关闭设置抽屉只在画面相关项真被改动时才重设会话分辨率；只改图标/主题时完全不碰 RDP
- `SetClipRect` 加了裁剪区缓存，参数没变不再调用 `SetWindowRgn`，去掉无谓重绘
- 设置抽屉、画面格子与构建输出统一：`bin\Release` 一个目录（不再出现 `bin\x64\Release` 的第二份产物）

### Removed

- `AgentDesk.App`（WinUI 3 控制台）：已被 WPF 控制台取代，且随重构失去共享代码、编译不过
- `AgentDesk.Surface`（独立无边框画面进程）：`WindowsFormsHost` 已能把 RDP 控件嵌进布局，不再需要跨进程贴窗口
- `UiSettings.BadgeBottomLeft`：从未被任何界面或逻辑使用
- 「画面状态 N（host=…）」这条临时调试日志

### Fixed

- 关掉自适应、调整窗口、再打开自适应后画面定格（右半为旧帧、右上黑块）：切换按「关缩放 → 定分辨率 → 等重排 → 开缩放 → 强制整窗重绘」执行
- 关设置抽屉时画面无条件闪一下：不再每次都重跑整套显示模式切换
- 铺满在自适应下被忽略（仍等比留边，和文案不符）：补上真正的 cover 分支
- 状态层开关毫无反应：徽标被 HWND 遮挡，已移到状态栏

## [0.1.0] - 2026-11-30

### Added

- 首次可运行：创建子会话、执法 agent、输入屏蔽、注销清理
