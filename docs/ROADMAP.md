# 待办与规划（2026-12-03 起）

来源：与 Anode（同架构开源实现，MIT）的工具面比对。只记要做的，不做的一并写清原因，免得反复讨论。

## P0 · 低成本增量（下一批就做）

### B1 `uia-set` —— 往控件里写值 ✅ 2026-12-04
- 已完成：`--value`（ValuePattern）、`--range`（RangeValuePattern，超界夹到边界）、`--expand` / `--collapse`、`--toggle on|off`（TogglePattern，最多重试 3 次）、`--scroll-into-view`（ScrollItemPattern）。
- 做完回读：value 写后 1.5 秒内比对（剥掉控件自己补的尾随换行），range 比对数值；只读、缺模式、找不到都直说原因。
- 真机结论：字符映射表上 value / toggle on|off / expand / collapse 全通；`--scroll-into-view` 对 Win32 下拉列表里的项会报「嘴上支持实际不给滚」，回执会提示先 `--expand`。
- 两项额外修复：老式对话框「确定」只认 EN_CHANGE（UIA 写值不触发），写完补一条通知点亮按钮；`uia-click` 点「确定」时 invoke 等不到回执，改成 2.5 秒超时返回，不再拖死 Agent。
- 未覆盖：RangeValuePattern 没有真机目标（本机没找到一个用滑块的经典 Win32 窗口），代码路径只有编译期保证。

### B2 `ps` + `kill` —— 列/杀子会话进程 ✅ 2026-12-04
- 已完成：`ps`（pid、进程名、会话号、窗口标题、启动时间、内存、是否受保护）、`kill --pid N | --name xxx [--all] [--force] [--tree]`。
- 判定：只动当前子会话内的进程；system / csrss / winlogon / dwm 等白名单直接拒，Agent 自身拒，explorer 要 `--force`；按名匹配到多个时默认只杀内存最大的那个。
- 真机结论：列 35 个进程、Session 列全对；`kill --name notepad` 只结束最大的一个并提示「同名还有 1 个没动」；`kill --name explorer` / `csrss` / Agent 自身都被拒且理由正确。

## P1 · 成本中等（P0 之后）

### T1 人机同席（临时接管）· M1 已落 2026-12-05，自动检测待做
- 场景只有一个：用户在控制台的预览画面里看着 agent 干活，发现它点错了，**直接在预览里自己动手**。用户在自己主桌面打字不算接管，两个会话本来就不冲突。
- 状态机两态，中间什么都不销毁：`AgentDriving` ⇄ `UserDriving(paused)`。paused 不是停 agent，是关一道命令闸——进程活着、会话 active、RDP 连接不断、正在跑的长作业**不杀**（`job list` 标「用户接管中」，输出继续采）。
- 判断谁在动：用户在预览里的输入也是经 `RdpHostWindow` 转进子会话的，所以**在转发层打标**（source=user / agent），不做画面分析、不靠 Raw Input。判据一条：用户源事件到达即 pause，目标延迟 < 50ms。
- pause 那一刻要做的三件事：关写命令闸（返回结构化 `PAUSED_BY_USER`，不是含糊失败）、丢弃队列里未 ack 的在途注入（否则两只手一起点）、给卡在 `uia-click` 超时等待里的调用发 cancel token。
- 记录四件，目标是给 agent 重建现场，不是给人看录像：
  1. 时长：起止时间戳、总秒数、输入事件数
  2. 前台窗口轨迹：进程 + 标题的切换序列
  3. 结构 diff：接管开始/结束各采一份 UIA 树快照，diff 出哪些控件值变了、哪些窗口开关了
  4. 画面：按变化采样（diff 超阈值才存），不逐帧——半小时逐帧能到几个 GB
- 交还三个触发：控制台点「交给 AI」（主用法）、预览窗 N 秒无输入自动交还（默认 5s，可配）、CLI `takeover resume`。交还时**强制**把变更摘要 + 当前截图 + 当前 UIA 状态注入 agent 下一轮，而不是等它来问——实测过的坑：agent 会拿 pause 前的旧画面继续点。
- 三条红线：
  1. **不记键值**。接管期间只记按键类别与数量，用户很可能就在子会话里输密码。
  2. paused 期间**只读可用**（`shot` / `uia-dump` / `ps` / `job output`），写全禁。它是「观察」，不是「失明」。
  3. 不设自动交还时长上限，用户明确不要「AI 自己断掉」；只做状态栏提示。
- M1 边界（先做这些，能独立验收）：状态机 + 闸门 + 手动「接管 / 交给 AI」两个按钮 + 结束产出「时长 + 窗口轨迹 + 首尾截图 + UIA diff」。**先不做**自动检测、逐帧录制。
- **2026-12-05 落地**：`takeover` 本来就有（`--for N` / `--release`，接管期间输入全拒），这次补上"交了多久、改了哪些窗口"：接管开始记窗口标题快照，交还时抓一次做差集，回执给「人工操作 N 秒 + 新开/关掉哪些窗口 + 先看状态再动手」。同时修了名单漏洞——`uia-set` / `wheel` / `shell` / `job run` / `job cancel` 之前能绕过人工接管。
- **2026-12-05 补全（检测后）**：用户一动手就自动接管（`InputWatcher` → `takeover` 25 秒、`auto=true`）、控制台顶栏「接管 / 交还」两个按钮、接手提示都已在真机跑通，第 38 行原来那句「还没做」已过期，见下方「一、接管这半」。检测复盘还揪出一个真缺陷：**到期后没有人收尾**——`until` 过期只是放行闸门，报告不落、过程帧不停、`since` 不清，下一段因此继承旧段时长。现在 Host 每秒查一次，停手够时长就自动 `FinishTakeover()` 落报告并交回；手动 `takeover` 也先给上一段收尾再开新段。
- **还没做**：UIA 首尾 diff 里"输入了哪些字"的进一步归因；过程帧在"极慢的连续变化"下的取舍（当前阈值 0.5，慢拖会累积到存，未做专项实测）。
- **2026-12-05 过程帧落地**：接管开始后每秒抓一张，跟上一张留下的比 64×36 灰度指纹（底部 8% 任务栏不参与；变化格子占比 ≥ 2% 或平均灰度差 ≥ 0.5 才存），存 `shots\takeover\frame-<id>-<seq>.jpg`，每段最多 60 张 / 40 MB；回执与 `takeover report` 都带 `frames`（序号 + 第几秒 + 路径）。实测：静置 20 秒只留 1 张（开拍那一下），第 2 秒窗口一最小化立刻补一张，之后 23 秒不再刷。
- 数据落 `%LOCALAPPDATA%\AgentDesk\takeover\<id>\`；CLI 加 `takeover status|resume|report`；MCP 同步。
- 文案口径：README 已经写了「也可以随时接手」，现在能做的只是「直接操作预览窗、AI 照旧乱点」，T1 落地才算把这句话兑现。

### B3 命令作业 `job run / list / output / cancel` ✅ 2026-12-04
- 已完成：`job run --path --args [--timeout]` 起完立刻返作业号；`job list`（状态/pid/输出量/命令行）；`job output --id [--offset] [--tail]` 游标增量取；`job cancel --id` 连子进程一起收。
- 状态机：`running` / `exited(退出码)` / `cancelled` / `timeout`；输出留在 Agent 内存，单作业上限 1 MB，超了置截断标记停写。
- 不进 `SerializedCommands`：作业不碰键鼠，不跟动作命令排队——实测作业在跑时 `status` 0.08 秒返回。
- 编码坑：控制台程序（ping / ipconfig / tasklist）输出的是 OEM 代码页，按 UTF-8 解全是乱码；改用 `GetOEMCP()` 取码页（中文 Windows = 936）。**不能**用 `CurrentCulture.TextInfo.OEMCodePage`——这台机器区域格式是英文，它给出 437，中文照样花。
- 真机结论：短任务拿退出码 7、`--offset` 续读返回「没有新输出」、`cancel` 与 `--timeout 4` 两个分支、多行中文输出全部正确。
- 代价：作业号和输出不落盘，Agent 重启后全丢（回执里已写明）。

### B4 `display` —— 子会话显示信息（只读 + 拒改）✅ 2026-12-04
- 已完成：`display` 读当前 `宽×高 @ 刷新率`、色深、缩放百分比，并记下 Agent 启动时的值；`display --reset` 回到启动值；`--width / --height / --bits / --hz` 改分辨率。
- **改分辨率在子会话里做不成**，实测两条证据：会话内 `EnumDisplaySettingsEx` 只枚举到 `2560×1440 32bpp 32Hz` 一个模式；`ChangeDisplaySettingsEx` 改成 1280×720 返回成功（0）但回读还是 2560×1440——RDP 虚拟屏静默忽略，尺寸在 `RdpHostWindow` 建立连接时由 `DesktopWidth/Height` 定死。
- 还有项目自身的硬约束：`SessionConstraints.EnsureMatchesPrimary` 要求子会话尺寸必须等于主屏，否则两个 explorer 共用图标缓存对刷（limitations 第 1 条）。
- 所以写路径做成诚实拒绝：目标与当前一致就说「不用改」（不白写一次注册表），不一致就把本会话可用模式和原因摆出来。
- 缩放（DPI）只读：要写 `HKCU\Control Panel\Desktop\LogPixels` 再注销才生效，做不成"改完立刻看效果"。
- 真机结论：读值 `2560×1440 @ 32Hz / 32 位色 / 缩放 100%`；改 1280×720 → 拒并给模式清单；改当前尺寸、`--reset` → 都说「不用改」。

## 多 agent 并行 · 三个方案

先划清：Anode 明说「一台 PC 一个座位，agents 轮流」；BgDesk 是「一个会话切最多 12 块，几个 agent 各占一块」。所以"并行"有两种完全不同的意思，别混。

### 方案 A · 桌面租约（软锁排队）✅ 2026-12-05
- 做法：动手前 `lease acquire`，拿到 120 秒令牌；别人 `wait` 排队，超时返回 `seat_busy`。每个动作自动续期，长时间停顿手动 renew。
- 效果：不是真并行，是"不打架地轮流"。对现在单座位结构改动最小。
- 成本：低～中（IPC 加令牌与排队，CLI/MCP 各加两条命令）。
- 建议：**先做这个**。
- **落地**：`lease` 命令（acquire / renew / release / status），按调用方名字归属，不传令牌；持有者之外发输入类命令直接回 `seat_busy` + 剩余秒数；只读命令不受影响；没租约时行为与以前一致。真机跑过 8 步全流程（空租 → 租下 → 别人被拒 → 本人能动 → 续期 → 别人释放被拒 → 本人释放 → 别人能动）。CLI / MCP 两处入口，HTTP 待补。

### 方案 B · 会话内分区（BgDesk 式）
- 做法：一个子会话切成 N 块（区域或虚拟桌面），每个 agent 绑定自己的窗口集合与坐标原点，键鼠事件只落在自己那块。
- 效果：看起来是并行，实际抢的是同一个会话的输入队列；单实例应用（Steam、剪映）仍会打架。
- 成本：高。要改坐标换算、焦点守卫、截图裁剪、UIA 过滤全部逻辑。
- 建议：等真有"两个 agent 同时干活"的需求再做。

### 方案 C · 多个子会话（真并行）
- 前提未验证：Windows 客户端版对同时存在的远程/子会话有授权限制，Anode 的文档直接把"一台 PC 一个座位"写成限制。
- 第一步不是写代码，是**实测**：在现有 Host 上试建第二个 child session，看是成功、被拒、还是把第一个踢掉。
- 成本：未知。若授权允许，改动集中在 Host（多会话表）和控制台（多画面格子）。
- 建议：先花半天实测，再决定要不要排期。
- **2026-12-05 已实测（跨机、双账户、防火墙放行 3389）：平台侧不给。** 认证两步都过（4624 type=3 / type=10，LSM id=41 会话仲裁两次，会话 16/17），但会话停在 `Conn` 进不了 `Active`，32 秒后被 LSM id=40 以原因代码 12 断开；console 全程 `Active` 没被顶掉。客户端版 Windows 不支持第二个活动交互会话，这条是 `termsrv.dll` 里的许可判定。
- **新路径（未验证）**：`termsrv.dll` 的那几个判定点正是 RDPWrap / SuperRDP 拆的东西——`SingleUserPatch`（去单会话限制）、`SLInitHook`（`bServerSku=1`、`lMaxUserSessions=0`、`bAppServerAllowed=1`）。装上 SuperRDP 后再跑一遍今天的实验，很可能子会话能常驻、方案 C 就活了，顺带把「console 让位」那套绕法也省掉。
- 但要注意：改的是系统文件、违反工作站版 EULA、每次 Windows 更新可能失效要跟 ini、杀软会拦。**只能作为用户自装的可选前置写进文档，绝不打进安装包。**

## 交付节奏

- **2026-12-03 13:10 之后**：等外部验收（v4 回执）跑完，先核 W4 那 2 小时的采样统计与内存/句柄曲线，确认没有遗漏的白屏窗口。
- 核完**先发一版**（已定：程序包，不是提示词）。
- B1–B4 已全部落地并真机验证（B4 的可写部分被平台限制挡住，已改为只读 + 明确拒绝）；剩下的是多 agent 方案与验证缺口，见下。
- 验证缺口（2026-12-04 收口）：`uia-set --range` ✅（鼠标属性「双击速度」，0~10）、`kill --tree` ✅（带对照组）、宿主↔子会话剪贴板 ✅（双向）、真机 UEFI + Secure Boot ✅（本机 Uefi/GPT/SB True，B1–B4 全跑过）。
- **多用户并发（2026-12-05 02:00 收口，结论：平台侧不可行）**：跨机实验做完了——VMware 里的 Win11（192.168.127.133）mstsc 连真机 192.168.127.1，第二管理员账户 `adtest2`，临时防火墙放行 3389。认证两步都过了（Security 4624 type=3 + type=10，各出现两次；LSM id=41「开始会话仲裁」两次，会话 16 / 17），但会话一直停在 `Conn` 进不了 `Active`，32 秒后被 LSM id=40 以「原因代码 12」断开，console 上的 XLNC 全程 `Active`、没被接管。两台机器、两个账户都齐了系统仍然不给第二个活动会话；而 AgentDesk 的子会话本身也占用 rdp 会话槽（`qwinsta` 里 `7a78...#0`），所以「两个用户各一个子会话」在客户端版上物理凑不出来。真要多用户验，得上 Windows Server + RDS 授权。测试账户与临时防火墙规则已清理。
- `job run --args` 的引号边界 ✅：`/c dir "C:\Program Files" /b /ad` 能正确列出带空格目录，`/c echo "含 空格 的 参数"` 原样到达——参数就是原样拼给 `CreateProcess` 的，引号按目标程序自己的规则解析。
- **多用户并发为什么没在无人值守时做**：真要验得从另一台机器 RDP 进来，而连接一旦成功就会顶掉 console 会话，执行通道跟着断，没人处理就卡死。2026-12-05 01:00–02:00 人在场时补跑了这一轮（结果见上一条），实测反而不顶 console，而是新会话被系统直接断掉，所以执行通道没受影响。
- 打包发布 ✅ 2026-12-05：0.1.4 已构建（Inno setup 53.4 MB + zip 78.6 MB）、tag `v0.1.4`、GitHub Release 已发，两个附件上传完成；安装→运行→`status`/`display`/`job` 全通，验完已卸载回滚（运行数据保留）。

### 发版形态（已定）

- 仓库：**公开** `https://github.com/XLNC-L/AgentDesk`。
- 包：**自包含**（`--self-contained`，win-x64），目标机不用装 .NET；三个程序各带自己的运行时。
- 包结构：`安装.cmd` + `tools\setup.ps1` + `app\`（控制台、Host、Agent、`cli\` 下的 CLI/MCP）。
- 上手两步：解压 → 双击 `安装.cmd` → 点「启动并连接」。
- 安装器里**四个询问，全部默认安全值**：
  1. 建快捷方式（默认 Y）
  2. 自动注册到 Claude Code / Codex（默认 Y，检测不到就跳过且不问）
  3. 开机自启（默认 N）
  4. 现在启动（默认 Y）
- 前置条件只留一条：Windows 10/11 Pro/Ent/Edu。PIN/Hello 那条挪到 FAQ。

## 未做项盘点（2026-12-05 11:55，逐条核过文档与源码，无 TODO/FIXME 残留）

| # | 项 | 状态 | 为什么没做 / 下一步 |
|---|---|---|---|
| 1 | T1 人机同席（接管） | ✅ 完成 | 手动/自动接管、到期自动交回、时长与窗口差集、过程帧、控制台按钮都已真机验过；UIA diff 的"改了哪些字"仍只到控件值一级 |
| 2 | 多 agent 方案 A 桌面租约 | ✅ 完成 | `lease` 四动作 + seat_busy 拦截，8 步真机流程全通；HTTP `/api/lease`、`/api/occupant` 已补 |
| 3 | 多 agent 方案 B 会话内分区 | 未开始 | 等真有「两个 agent 同时干活」的需求，成本高 |
| 4 | 多 agent 方案 C 多子会话 | 实测判死 | 平台限制已实测确认；SuperRDP 是新路径，**未复测** |
| 5 | 代码签名 | 缺 | SignPath 申请被拒，0.1.4 仍未签，SmartScreen 会拦 |
| 6 | MCP 端到端验证 | ✅ 完成 | 真机 stdio 探针跑通：38 个工具，`status` / `display` 全 OK；`docs/MCP.md` 已按实际补到 38 |
| 7 | Release 页缺校验信息 | ✅ 完成 | v0.1.4 / v0.1.5 说明里都有 sha256 + 字节数 + `Get-FileHash` 用法 |
| 8 | `AgentDeskLongRun` 触发器 | ✅ 完成 | 过期的一次性触发器已移除，改为纯手动（触发器数 0），参数指回 E 盘 |
| 9 | limitations 缺 SuperRDP 条目 | ✅ 完成 | 第 163 行补「可选前置：RDPWrap / SuperRDP」，写明补丁点、EULA、更新失效、不随包分发 |
| 10 | B4 改分辨率 | 明确不做 | 只读 + 诚实拒绝，已封版，不是欠账 |
| 11 | README 版本号 | ✅ 完成 | 0.1.4 已推；0.1.5 发版时同步到 0.1.5 |

## 剩余待办（2026-12-05 0.1.5 发版后盘点）

按「用户能感知到缺什么」排序，不按实现难度。

### 一、接管这半（2026-12-05 完成）

1. ✅ **用户一动手就自动接管**：控制台在预览画面挂低层键鼠钩子（`InputWatcher`），画面里的点击/按键立刻发 `takeover`（25 秒、`auto=true`），不掐断 agent 连接。画面没连（遮罩还在）时不触发——那时候 agent 看不到你在做什么，接管没意义
2. ✅ **暂停语义**：`status` 带 `paused` / `takeoverId` / `takeoverAuto`；MCP 每轮先查一次，人在操作就在回执最前面插「⏸ 人正在操作画面…先观察」；CLI 拒绝输入时直接告诉 agent「先别继续发命令，等他交回」
3. ✅ **报告落盘 + `takeover report`**：`%LOCALAPPDATA%\AgentDesk\takeover\<id>.json`，留最近 60 份，列表看最近几次、`--id` 看详情
4. ✅ **UIA 值 diff + 首尾截图**：接管前后各抓一次控件值，回执写「标题：「旧」→「新」」；截图 `takeover-before/after-<id>.jpg`
5. ✅ **控制台按钮**：顶栏「接管 / 交还」，点一次接管 90 秒，再点交还并把变更摘要写进副标题


### 二、多 agent（P2）

6. ✅ **`/api/lease` 的 HTTP 入口**：`HttpGateway` 白名单已含 `Lease` / `Occupant`（`Http/HttpGateway.cs:82`），`docs/HTTP.md` 命令清单也列了 `lease` / `occupant`。
7. **方案 B 会话内分区**：等真有"两个 agent 同时干活"的需求再做，成本高、收益未验证。
8. **方案 C 多子会话 + SuperRDP 复测**：平台限制已实测判死，SuperRDP 是唯一新路径，但改 `termsrv.dll` 违反工作站 EULA、每次 Windows 更新失效、杀软会拦。要不要复测先定态度：只能私人实验，不能进发行版。

### 三、发布与分发（P3）

9. **代码签名**：SignPath 被拒。备选是 Azure Trusted Signing（要企业资质）、Certum / Sectigo 便宜 OV 证书（个人可买，约 ¥1000/年）、或继续不签 + 文档里写清 SmartScreen 步骤。
10. ✅ **MCP 注册进安装器**：改成不问了——安装器与 zip 版 `setup.ps1` 都不再碰你的 AI 客户端配置，改为打印「先 `agentdesk-cli prompt` 复制说明、要注册就填 `agentdesk-mcp.exe` 路径」三步，注册由人自己决定
11. ✅ **`PromptText` 补租约与接管**：写着"动手前 lease 租座位、干久了 renew、干完 release"，以及"人随时会接手，看到人在操作就停手观察"

### 四、小账（2026-12-05 清完）

12. ✅ `agentdesk-cli windows` 加了 `fg` 列（`*` 是前台窗口），接管 diff 里也会写「焦点从「A」挪到了「B」」
13. ✅ README「也可以随时接手」改成实际行为：在画面上动手 → 就地暂停 → 停手 25 秒自动交回并附摘要
14. ✅ `AgentDeskLongRun` 的 Description 用 `Register-ScheduledTask -Xml -Force` 补上了
15. ⬜ 小黑盒帖子发出后的评论回复（用户侧，不属于代码）
16. ✅ **子会话被别的程序占着时能看清是谁**：`occupant` 列出所有加载 `mstscax` 的第三方进程（本机是豆包画中画的 `pip_main.exe`），失败卡片直接写出来并让人「关掉它再点再试一次」。**只提示、不替人下手**（用户拍板：去结束别人的程序这件事不替你做）；CLI 的 `--kick` 留在 CLI 里没接进界面。**没做**：自动踢、把自己被踢后自动重连
17. ✅ **观看模式凭什么挡住输入（查清了）**：不是 mstscax 的 `EnableMouseInput` / `EnableKeyboardInput`（只写，读回一律「不支持」），是 WinForms 层的 `_control.Enabled = false`——Windows 把 `WS_DISABLED` 顺着 `UIMainClass → UIContainerClass → IHWindowClass`（Input Capture Window）传下去，键鼠消息压根到不了客户端。UIA 实测：关观看 `enabled=True`，开观看 `enabled=False`，关回来又 `True`。两个 COM 开关已删，日志改成读控件 HWND 的 `IsWindowEnabled`




## 明确不做

- 音频通道（座位内录音/放音）：场景不重叠。
- 虚拟手柄（ViGEmBus）：只有游戏自动化用得上。
- Android 模拟器 / adb：超出工具定位。
- Steam 启动封装：`shell` 已够。
- 安全沙箱：Anode 和我们都不是沙箱，座位跑在用户自己账号下。这一条不承诺、不改文案。
