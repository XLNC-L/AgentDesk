# agentdesk-cli

给外部 agent（Claude Code、Codex、Cursor、自己的脚本）用的命令行入口：把点击、输入、截屏这些动作送进 AgentDesk 的子会话，全程不抢前台焦点。

控制台是给人看的，它是给程序用的。

## 前置

先查询状态。CLI 会尝试通过控制台或已注册的登录任务唤起 Host，查询本身不创建分身。

```powershell
agentdesk-cli status
```

没跑会直接告诉你（退出码 3），不会抛一串英文异常。

安装：

```powershell
.\tools\install-cli.ps1          # 发布单文件并加进用户 PATH
.\tools\install-cli.ps1 -Uninstall
```

装到 `%LOCALAPPDATA%\AgentDesk\bin\agentdesk-cli.exe`，只改当前用户的 PATH，不要管理员权限。新开的终端才认得这个命令。

## 命令

| 命令 | 参数 | 作用 |
| --- | --- | --- |
| `status` | — | 会话、Agent、输入屏蔽、观看模式、谁在操作 |
| `whoami` | — | 这次调用被认成谁、凭什么认出来的 |
| `capture` | `--out 路径` `--max-width N` | 抓子会话画面，stdout 输出图片路径 |
| `click` | `--x` `--y` `--button left\|right\|middle` `--clicks 2` | 点一下，`--clicks 2` 是双击 |
| `rightclick` | `--x` `--y` | 右键（等于 `click --button right`） |
| `doubleclick` | `--x` `--y` | 双击（等于 `click --clicks 2`） |
| `drag` | `--from "x,y"` `--to "x,y"` `--button` `--steps 24` | 按下拖过去，中间分步移动 |
| `clipboard` | `--set "…"` | 不带 `--set` 读剪贴板，带了写入 |
| `push` | `--from "本地路径"` `--to "目标路径"` | 把文件放进子会话能访问的位置，输出目标全路径 |
| `move` | `--x` `--y` | 移动指针 |
| `pointer` | `--size N` `--on` / `--off` | agent 鼠标指示圈：在子会话画面里画一个柔光圆环标出 agent 正在点哪儿（暗底亮蓝、浅底深蓝，自动切），点击穿透、不抢焦点、不动画面里的东西；动完 1.4 秒淡成一颗常驻淡影留在最后位置（人随时看得出 agent 停在哪），只有人接管/操作期间才收起，交回再放回原处。不带参数只看当前状态。默认 80 px，画中画下自动放大到 136 px |
| `wheel` | `--x` `--y` `--delta N` | 滚动，正数向上 |
| `type` | `--text "…"` | 输入文本；不给 `--text` 就读标准输入 |
| `key` | `--keys "Ctrl+S"` | 组合键 |
| `windows` | — | 列子会话的顶层窗口（handle / pid / fg / class / title）；`fg` 打 `*` 的是前台窗口 |
| `uia` | `--window "标题"` `--depth 5` `--max 200` | 导出控件树：类型、名字、矩形、可用动作 |
| `uia-set` | `--name` / `--automation-id` `--value` `--range` `--toggle on\|off` `--expand` `--collapse` `--scroll-into-view` | 往控件里写值（走 UIA 模式，不点坐标也不打字），写完回读 |
| `ps` | `--name 过滤` | 列子会话里的进程：pid、名字、会话号、内存、启动时间、是否受保护、窗口标题 |
| `kill` | `--pid N` 或 `--name 名` `--all` `--force` `--tree` | 结束子会话里的进程。同名多个时默认只结束内存最大的那个，`--all` 才全清 |
| `ocr` | `--window "标题"` / `--pid N` `--find "字"` `--out 路径` `--no-annotate` | 认屏幕上的字：每行文本 + 桌面坐标 + 标注图（UIA 空的自绘界面用） |
| `find` | `--text "字"` `--window "标题"` / `--pid N` `--click` `--auto-activate` `--force` `--button` `--double` | 按字定位，点这几个字自己的中心；目标不在前台时拒点，`--auto-activate` 先切前台重认，`--force` 硬点 |
| `wait` | `--window "标题"` / `--gone "标题"` / `--state Running` / `--stable` `--timeout 30` `--interval 400` | 等条件成立，满足即返回 |
| `diff` | `--since 基准.png` `--out 当前.png` `--threshold 8` | 抓图；给基准就比出变化比例和变化矩形 |
| `shell` | `--path notepad.exe` `--args "…"` `--wait 3000` | 起程序；带 `--wait` 等它退出，回退出码和 stdout/stderr |
| `job` | `run --path … --args "…" [--timeout N]` / `list` / `output --id N [--offset N] [--tail N]` / `cancel --id N` | 后台作业：起完立刻返回作业号，输出留在 Agent 内存里按 `--offset` 增量取，不占命令通道 |
| `display` | `--width N` `--height N` `--bits N` `--hz N` `--reset` | 读子会话分辨率 / 色深 / 刷新率 / 缩放；改分辨率在 RDP 子会话里改不动，会直说原因 |
| `start` | — | 让后台服务建会话 |
| `logoff` | — | 注销当前会话 |
| `shutdown` | — | 后台服务退出（先注销） |
| `watch` | `--off` | 观看模式：只读，键鼠进不去 |
| `takeover` | `--for 120` `--reason "…"` / `--release` / `report [--id 编号]` | 把控制权交给人工 N 秒（到点自动交回），或立刻交回；交还时回执给出人工操作了几秒、窗口增删、焦点挪动、控件值变化、对照截图；`report` 查历史接管记录 |
| `lease` | `--ttl 120` `--reason "…"` / `--renew` / `--release` / `--status` | 座位租约：多个 agent 抢同一个子会话时，先租到的才许动手，其余的拿 `seat_busy` |
| `audit` | `--tail 20` | 最近谁做了什么，按人话打印 |
| `prompt` | — | 打印整段接入说明（三种调用方式 + 坐标规则 + 常用命令），贴给别人用 |
| `block` | `--off` | 输入屏蔽：挡本机键鼠进子会话 |
| `env` | — | 环境自检 |

全局参数：`--client "名字"`、`--json`。

## 坐标

子会话桌面的像素坐标，左上角 `0,0`，原点跟着**主屏分辨率**（不是控制台窗口大小）。标准流程：

```powershell
agentdesk-cli capture --out shot.jpg   # 看图量位置
agentdesk-cli click --x 800 --y 520
```

`capture` 默认把图缩到 1280 宽（一张 2560 原图 PNG 五兆多，看图用不上），所以**不要直接拿图上量到的坐标去点**。这件事不用你记：`capture` 每次都会把两个尺寸一起回给你——

```
C:\…\shot.png · 图 1280x720，桌面 2560x1440（缩放 0.5）
坐标用桌面像素：图上的点 ×2 之后才是 --x / --y；要原尺寸图就加 --max-width 0。
```

`--json` 时同样有结构化的字段，MCP / HTTP 那类调用方直接读就行：

```json
{"ok":true,"data":{"path":"…","width":1280,"height":720,
 "desktopWidth":2560,"desktopHeight":1440,"scale":0.5}}
```

`--max-width 0` 抓原尺寸，此时图上的点就是 `--x/--y`，返回里会写"坐标就是桌面像素"。

想完全避开换算，用 `uia` —— 它给的矩形本来就是桌面像素，不用看图。


## 按名字点，别猜坐标

`uia` 把子会话的控件树摊开，每行是"类型、名字、坐标、尺寸、能做什么"：

```powershell
agentdesk-cli uia --window "Notepad" --depth 4
# 类型      名字        x,y        宽x高      动作
# Document  文本编辑器  321,356    1268x627   value
# MenuItem  文件        325,318    54x37      invoke,expand
# Button    保存        780,318    56x32      invoke
```

一个按钮在这里约 120 字节，在截图里是几十 KB 像素。先 `uia` 找目标，再拿它的 `x+width/2, y+height/2` 去 `click`，就不用对着图量坐标了。找不到想要的名字就加大 `--depth`；列表太长用 `--window` 只导一个窗口。

## 往控件里写值，别打字

`uia-set` 走控件自己的 UIA 模式，不抢焦点、不按键，写完回读：

```powershell
agentdesk-cli uia-set --name "用户名" --value "admin"
agentdesk-cli uia-set --name "字体(F):" --type ComboBox --expand
agentdesk-cli uia-set --name "高级查看(V)" --type CheckBox --toggle on
agentdesk-cli uia-set --name "缩放" --range 150
agentdesk-cli uia-set --name "宋体" --type ListItem --scroll-into-view
```

- 写完 1.5 秒内回读控件值，没变就报「写了但没生效」，不假装成功
- 只读、不支持这种模式、名字找不到，都直说是哪一条
- 老式 Win32 对话框的「确定」只认 EN_CHANGE，UIA 写值不触发它，所以写完会补一条通知把按钮点亮
- 滑块超界会夹到边界并在回执里说明
- 会关窗口的按钮（确定 / 完成 / 退出）经常等不到 UIA 回执，`uia-click` 2.5 秒就返回，让你自己回来看现状

## 起了进程，要能看见、能收回

```powershell
agentdesk-cli ps                       # 子会话里都有什么在跑
agentdesk-cli ps --name chrome         # 只看 chrome
agentdesk-cli kill --name chrome       # 同名多个时只结束内存最大的那个
agentdesk-cli kill --name chrome --all # 一次全清
agentdesk-cli kill --name explorer --force   # 桌面外壳默认不动
```

只动子会话里的进程。`csrss` / `winlogon` / `dwm` 这类系统关键进程和 Agent 自己一律拒绝，理由写在回执里。

## 长任务放后台，别堵着通道

编译、下载、渲染这种几分钟的活，`shell --wait` 会把后面所有命令卡住，中途也看不到进度。用 `job`：

```powershell
agentdesk-cli job run --path cmd.exe --args "/c dir /s /b C:\Windows"   # 立刻回作业号
agentdesk-cli job run --path ping.exe --args "-n 30 127.0.0.1" --timeout 10
agentdesk-cli job list                                                 # 状态 / pid / 已留多少输出
agentdesk-cli job output --id 1                                        # 从头取
agentdesk-cli job output --id 1 --offset 4096                          # 接着上次的位置取
agentdesk-cli job cancel --id 1                                        # 连同子进程一起收
```

- 起完立刻返回作业号，期间 `status`、`capture`、`click` 照常走，不排队
- 输出走游标：把上一次返回的 offset 带回来接着取，既不重复也不漏；取完会说明「没有新输出」
- 每个作业最多保留 1,048,576 个 UTF-16 代码单元，超出后标记截断。需要全量输出时请重定向到文件再 `pull-file`
- 保留最近结束的 32 个作业和全部运行中的作业。取消请求成功后，等进程退出且输出收尾后再显示已取消。结束进程失败时可以重试
- 状态四种：`还在跑` / `已结束(退出码)` / `已取消` / `超时`
- **输出只在 Agent 内存里**，Agent 重启（换分身、Host 重启、注销会话）之后旧作业号就查不到了
- 输出按系统 OEM 代码页解（中文 Windows = 936），`ping` / `ipconfig` / `tasklist` 的中文正常；吐 UTF-8 的程序（python、node、git）反过来会乱，让它们自己 `chcp 65001`

## 画面多大，先问一声

```powershell
agentdesk-cli display                    # 当前 2560×1440 @ 32Hz，32 位色，缩放 100%
agentdesk-cli display --reset            # 回到 Agent 启动时的值
```

分辨率、色深、刷新率、缩放百分比都能读出来，坐标换算、`--max-width` 取多少、判断画面是不是被改过，都靠这个。

改分辨率这块得说清楚：**子会话是 RDP 虚拟屏，会话内改不动**。会话里只枚举得到一个模式，`ChangeDisplaySettingsEx` 改别的尺寸会返回成功但回读不变（驱动静默忽略）；而且项目本身要求子会话尺寸等于主屏，否则两个 explorer 的图标缓存会互刷。所以 `display --width/--height` 现在会直接拒绝并列出本会话可用模式，不会假装改成功。缩放同理只读，要改去「设置 → 显示」。

## 等条件，别 sleep

```powershell
agentdesk-cli shell --path notepad.exe
agentdesk-cli wait --window "Notepad" --timeout 15   # 窗口一出现立刻返回
agentdesk-cli wait --stable --timeout 10             # 连续两次指纹一致（变化格子 ≤2% 且平均灰度差 ≤0.5，任务栏不算）
agentdesk-cli wait --state Running                    # 等会话状态到位
```

条件满足就返回并打印耗时，超时返回退出码 `1`。

## 只比变化的那一块

```powershell
agentdesk-cli diff --out before.png            # 先存个基准，记住路径
agentdesk-cli click --x 700 --y 600
agentdesk-cli diff --since before.png          # 变化 0.06%（577 像素，阈值 8）
                                               # 区域 x=203 y=148 1068x558
```

不用再传一张全屏图给模型看：几百字节就知道"点这一下到底有没有反应"。`--threshold` 调高可以忽略抗锯齿噪点，调 0 则是逐像素严格比。

## 拖、双击、右键、剪贴板、投文件

```powershell
agentdesk-cli drag --from "8,97" --to "178,97"          # 从行首拖到行尾，选中整行
agentdesk-cli doubleclick --x 76 --y 97                 # 双击选中一个词
agentdesk-cli rightclick --x 76 --y 97                  # 右键菜单
agentdesk-cli key --keys "Ctrl+C"
agentdesk-cli clipboard                                 # 读出来，验证刚才选中的是什么

agentdesk-cli clipboard --set "要粘的内容"               # 先写，再 Ctrl+V 粘
agentdesk-cli push --from ".\report.docx" --to "C:\Users\XLNC\Desktop\report.docx"
agentdesk-cli shell --path cmd.exe --args "/c dir" --wait 3000   # 退出码 + stdout
```

- **拖拽**必须分步走（默认 24 步、每步 12 ms）。一步到位的移动很多程序认不出是拖，只当鼠标瞬移。
- **双击**两次按下之间停 70 ms，超过系统双击间隔就会变成两次单击。
- **`push`** 是复制到目标路径，因为子会话和主会话共用同一个文件系统；目标目录不存在会自动建。不给 `--to` 就落到 `%TEMP%`。
- **`shell --wait`** 会等进程退出，回退出码和 `stdout` / `stderr`（各截 1600 字符）。不带 `--wait` 只报 pid，适合启动 GUI 程序。
- 剪贴板是子会话自己的那一份，和本机桌面互不影响。

## 状态不对，返回里会直说

不用背这些规则，返回里写着：

| 情况 | 返回里是这样 |
| --- | --- |
| 坐标不在桌面上 | 拒绝执行，给出桌面范围：`坐标 (3000,200) 不在子会话桌面内（桌面 2560x1440，范围 x 0..2559 / y 0..1439）` |
| 点空了 | `已点击 (20,1350) → 桌面（这个位置没有窗口，可能点空了）`，正常是 `已点击 (700,500) → 「无标题 - Notepad」` |
| 拖拽起点落错 | `已拖拽 (600,300) → (800,400)，起点落在 「无标题 - Notepad」` |
| 抓到的图全黑 | 追加 `注意：这张图几乎全黑（平均亮度 0.4）。子会话可能还没登录、屏幕已锁定，或桌面正处在安全桌面（UAC）` |
| 起的程序秒退 | 退出码非 0 算失败：`立刻退出，退出码 9 —— 路径、参数或权限可能不对`；退出码 0 则不报错，但提示要输出就加 `--wait` |
| `uia --window` 没匹配到 | `↑ 没找到标题含「xxx」的窗口，这份是退回整个桌面的结果。先 windows 看真实标题` |
| 观看模式下动手 | `输入命令被拒绝（这是只看不动的状态）…要交回给 agent 操作，先 agentdesk-cli watch --off` |
| 会话没起来 / 已注销 | `子会话还没就绪，Agent 没连进来。先 agentdesk-cli start…` / `Agent 连接已断开（子会话可能已注销）…` |
| 会话已经在跑还去 start | 不报错：`会话已经在跑（子会话 17），直接用就行，不用重建。` |
| 控制台没开就 start | 后台 Host 可以独立创建分身。若 Host 未启动，CLI 会尝试通过已注册的登录任务唤起服务。 |
| 会话正在启动中又 start | 不重建，只回：`会话正在启动中（Connecting），别重复请求。用 status 看进度` |
| `type` 的落点 | 回执带落点窗口：`已输入 4 个字符 → 「控制面板」`；前台是桌面时明说 `大概率一个字都没进去，先 window --action activate` |

## 人在操作，就把手拿开

`agentdesk-cli takeover --for 120 --reason "我来调一下窗口"`

接了这条，接下来 120 秒里 agent 的点击、拖拽、输入、按键、写剪贴板全部被拒，回执会告诉你还剩几秒：

```
人工正在操作，输入被拒绝。还剩 59 秒自动交回（原因：我来调一下窗口）。要立刻拿回控制权：agentdesk-cli takeover --release。
```

到点自动交回，不用管；想提前拿回来就 `takeover --release`。

`status` 里能看到现在归谁：

```
控制权    人在操作，还剩 59 秒自动交回（我来调一下窗口）
```

交还的时候不只说"交回了"，会把人干了什么带给你：

```
已交回给 agent，输入命令恢复。人工这次一共操作了 42 秒；新开 2 个窗口（无标题 - 记事本、设置）；关掉 1 个（计算器）。接手前先用 agentdesk-cli windows 看一眼现在的状态，别按交接前的旧画面继续点。
```

窗口增删是交接前后各抓一次标题做的差集；没增删也会明说（"可能只是改内容、填表单"），免得你以为什么都没发生就接着按老步骤走。

**你不敲命令也行**：在控制台的画面里直接点、直接敲，控制台会自己发一次 25 秒的接管（`auto=true`），顶栏按钮写「交还」；停手 25 秒自动交回。画面还没连上（遮罩上写着"正在连接画面"）时不会触发——那时候 agent 看不到你在做什么，接管没意义。

接管不只比窗口，还比控件值：

```
已交回给 agent，输入命令恢复。人工这次一共操作了 18 秒。窗口没有增删，可能只是改内容、填表单、勾选项。焦点从「无标题 - 记事本」挪到了「设置」。2 处值改动（搜索框：「abc」→「def」；开关：「Off」→「On」）。对照截图：…\takeover-before-20261205-125830.jpg → …\takeover-after-20261205-125830.jpg。完整记录：agentdesk-cli takeover report --id 20261205-125830。
```

每段接管都会落一份 `%LOCALAPPDATA%\AgentDesk\takeover\<编号>.json`（留最近 60 份），事后能查：

```powershell
agentdesk-cli takeover report                    # 最近 20 次：时间、自动还是手动、几秒、一句变化
agentdesk-cli takeover report --id 20261205-125830   # 那一份的全文（缩进、中文不转义）
```


## 两个 agent 抢同一个座位

`lease` 是给"不止一个 agent 连这台机器"的情况用的。先租到的才许动手：

```powershell
agentdesk-cli lease --ttl 120 --reason "跑一组回归"   # 座位归你，120 秒
agentdesk-cli lease --renew                            # 干久了续一下
agentdesk-cli lease --release                          # 干完让出来
agentdesk-cli lease --status                           # 谁在占、还剩几秒
```

别人这时候发输入类命令（点击、输入、`uia-set`、`shell`、`job run`…）会被拒，回执里带剩余秒数和持有者：

```
座位被「租约流程A」占用，还剩 59 秒（seat_busy）。等它释放，或者用它自己的名字调用；抢之前先 agentdesk-cli lease --status 看谁在占。
```

只读命令不受影响：截图、枚举窗口、看作业输出、读剪贴板照样能用，所以排队的一方可以先看、攒计划，等租约空出来再动手。**没租约时一切照旧**，单 agent 用不需要管这条。

租约按调用方名字归属（`--client`，MCP 读 `AGENTDESK_CLIENT`），同名即同一席位，不传令牌。

## 谁做了什么，能查

动作类命令都会落一行审计，位置 `%LOCALAPPDATA%\AgentDesk\logs\audit.jsonl`（4 MB 轮转到 `.1`）。移动鼠标、滚动、纯查询不记，否则一天就上百兆。

```powershell
agentdesk-cli audit --tail 20
```

```
审计日志  C:\Users\XLNC\AppData\Local\AgentDesk\logs\audit.jsonl
  23:25:45  ✓  Doubao Code  正在启动程序  2250ms  已启动 cmd.exe（pid=52796）退出码 0
  23:25:48  ✓  Doubao Code  正在点击  3213ms  已点击 (400,300) → 「无标题 - Notepad」
```

## 危险动作要确认

下面这些默认被拒，返回里说明原因：

- `logoff`、`shutdown` —— 掀会话 / 停服务
- `push` 的目标落在 `Windows`、`System32`、`Program Files`、启动目录
- `shell` 跑 `.ps1` `.bat` `.cmd` `.vbs` `.js` `.hta` `.msi` `.reg`

确实要做就加 `--allow-dangerous`，它会连同调用方一起写进审计：

```powershell
agentdesk-cli shutdown --allow-dangerous
```

## 排队

点击、拖拽、输入、按键、写剪贴板、投文件、起程序是一条一条来的 —— 一次点击是一对按下/抬起，两串动作交错会点出怪东西。多个 agent 同时动手时后面的会等，`status` 里显示：

```
排队      1 个操作正在等前面的做完
```

等超过 15 秒会直接回失败，告诉你前面还有几个卡着。

## 谁在操作

控制台顶部那行显示"哪个工具、在干什么"。名字按这个顺序取，先到先得：

1. `--client "Claude Code"`
2. 环境变量 `AGENTDESK_CLIENT`
3. 环境变量指纹（`CLAUDECODE`、`CLAUDE_CODE_*`、`CODEX_*`、`CURSOR_*`、`CLINE_*`、`WINDSURF_*`、`TRAE_*`、`CODEBUDDY_*`、`AIDER_*`、`GEMINI_CLI`、`OPENCODE`、`KIRO_*`）
4. 父进程链的进程名（`claude`、`codex`、`Cursor`、`Windsurf`、`Trae`、`Qoder`、`Antigravity`、`CodeBuddy`、`Kiro`、`Aider`、`gemini`、`opencode`、`copilot`；`node`/`python`/`pwsh`/`cmd`/`Code.exe` 这类壳子会跳过继续往上找，最多 6 层）

**四级都没认出来时，动手的命令直接不执行**，退出码 `4`，并告诉你三种署名方式。这条是故意的：控制台顶部要写"谁在操作"，与其显示一个没意义的占位名，不如让调用方把名字说清楚。

觉得规定太死可以 `--anonymous`，它会以"匿名调用方"的身份执行，控制台照样显示得出来。**它的优先级最高**：明确说了不署名，就不会被环境变量指纹或父进程链改写。

```powershell
agentdesk-cli whoami        # 看这次被认成谁、依据是什么
```

只读命令（`status`、`windows`、`env`、`whoami`）不需要署名，也不会更新这个名字，所以 agent 中途查状态不会把真名冲掉。

## 输出与退出码

- 默认输出人话，成功时 stdout 就是结果值（例如图片路径、窗口表）
- `--json` 原样透出 Host 的响应，给脚本解析
- 退出码：`0` 成功 · `1` 失败 · `2` 用法错误 · `3` 后台服务没运行 · `4` 没报名字

## 会被拒绝的情况

- 观看模式开着：所有输入类命令返回 `ok:false`，"观看模式只读"
- 输入屏蔽开着：只挡本机物理键鼠，agent 通道不受影响
- 子会话已注销：先 `start`，或去控制台点「重新开一个分身」
- `window --action close` 撞上标题带 `*`（有改动没保存）：不发 `WM_CLOSE`，回 `ok:false` 并给两条出路（先 `key --keys Ctrl+S` 存盘，或加 `--force` 硬关），退出码 `1`
- 退出码 `4`：没报名字，见上一节

## 典型一轮

```powershell
$env:AGENTDESK_CLIENT = "Claude Code"

agentdesk-cli capture --out C:\temp\before.jpg
agentdesk-cli click --x 640 --y 400
agentdesk-cli type --text "hello"
agentdesk-cli key --keys "Return"
agentdesk-cli capture --out C:\temp\after.jpg
```

每一步都是独立进程、独立 IPC 往返，没有会话状态；失败重试一条命令即可。
