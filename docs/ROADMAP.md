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

### 方案 A · 桌面租约（软锁排队）
- 做法：动手前 `lease acquire`，拿到 120 秒令牌；别人 `wait` 排队，超时返回 `seat_busy`。每个动作自动续期，长时间停顿手动 renew。
- 效果：不是真并行，是"不打架地轮流"。对现在单座位结构改动最小。
- 成本：低～中（IPC 加令牌与排队，CLI/MCP 各加两条命令）。
- 建议：**先做这个**。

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

## 交付节奏

- **2026-12-03 13:10 之后**：等外部验收（v4 回执）跑完，先核 W4 那 2 小时的采样统计与内存/句柄曲线，确认没有遗漏的白屏窗口。
- 核完**先发一版**（已定：程序包，不是提示词）。
- B1–B4 已全部落地并真机验证（B4 的可写部分被平台限制挡住，已改为只读 + 明确拒绝）；剩下的是多 agent 方案与验证缺口，见下。
- 验证缺口（2026-12-04 收口）：`uia-set --range` ✅（鼠标属性「双击速度」，0~10）、`kill --tree` ✅（带对照组）、宿主↔子会话剪贴板 ✅（双向）、真机 UEFI + Secure Boot ✅（本机 Uefi/GPT/SB True，B1–B4 全跑过）。
- **多用户并发（2026-12-05 02:00 收口，结论：平台侧不可行）**：跨机实验做完了——VMware 里的 Win11（192.168.127.133）mstsc 连真机 192.168.127.1，第二管理员账户 `adtest2`，临时防火墙放行 3389。认证两步都过了（Security 4624 type=3 + type=10，各出现两次；LSM id=41「开始会话仲裁」两次，会话 16 / 17），但会话一直停在 `Conn` 进不了 `Active`，32 秒后被 LSM id=40 以「原因代码 12」断开，console 上的 XLNC 全程 `Active`、没被接管。两台机器、两个账户都齐了系统仍然不给第二个活动会话；而 AgentDesk 的子会话本身也占用 rdp 会话槽（`qwinsta` 里 `7a78...#0`），所以「两个用户各一个子会话」在客户端版上物理凑不出来。真要多用户验，得上 Windows Server + RDS 授权。测试账户与临时防火墙规则已清理。
- `job run --args` 的引号边界 ✅：`/c dir "C:\Program Files" /b /ad` 能正确列出带空格目录，`/c echo "含 空格 的 参数"` 原样到达——参数就是原样拼给 `CreateProcess` 的，引号按目标程序自己的规则解析。
- **多用户并发为什么没在无人值守时做**：真要验得从另一台机器 RDP 进来，而连接一旦成功就会顶掉 console 会话，执行通道跟着断，没人处理就卡死。2026-12-05 01:00–02:00 人在场时补跑了这一轮（结果见上一条），实测反而不顶 console，而是新会话被系统直接断掉，所以执行通道没受影响。
- 打包发布至今未做；B1–B4 的代码已本地提交（`2404c92` 之后），未 push、未发版（版本仍 0.1.3）。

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

## 明确不做

- 音频通道（座位内录音/放音）：场景不重叠。
- 虚拟手柄（ViGEmBus）：只有游戏自动化用得上。
- Android 模拟器 / adb：超出工具定位。
- Steam 启动封装：`shell` 已够。
- 安全沙箱：Anode 和我们都不是沙箱，座位跑在用户自己账号下。这一条不承诺、不改文案。
