---
name: agentdesk
description: 在 AgentDesk 的 Windows 子会话里操作图形界面——截屏、点击、输入、按键、启动程序。当用户要求"看一眼那个桌面分身""在子会话里点一下/输入/截屏""操作 AgentDesk 的画面"，或当前工作必须把手伸进一个不抢前台焦点的隔离桌面时使用。
---

# AgentDesk

AgentDesk 在本机开一个 Windows 子会话（独立桌面），把画面嵌进控制台。你通过 `agentdesk-cli` 在那个桌面里干活，用户能实时看着，随时接管。

## 先确认能不能用

```powershell
agentdesk-cli status
```

- 退出码 `0` 且 `状态` 是 `Agent 运行中`：可以开工
- 退出码 `3`：后台服务没跑，告诉用户"先在 AgentDesk 控制台点『启动并连接』"
- 找不到命令：`.\tools\install-cli.ps1` 装一下，或者直接用仓库里的完整路径

## 自报家门

第一次调用前设一次环境变量，控制台顶部就会显示你的名字，用户知道是你在动手：

```powershell
$env:AGENTDESK_CLIENT = "Claude Code"
```

不设也能自动猜（`CLAUDECODE` 之类的环境变量、父进程名），但**猜不出来时动手的命令会被拒绝、退出码 4**，所以显式设置最稳。不确定被认成什么就先跑 `agentdesk-cli whoami`。

## 干活的基本套路

**永远先看图，再动手。**

```powershell
agentdesk-cli capture --out $env:TEMP\screen.jpg   # stdout 是图片路径，读那张图
agentdesk-cli click --x 812 --y 466                # 坐标从图上量，左上角 0,0
agentdesk-cli type --text "要输入的文本"
agentdesk-cli key --keys "Return"
agentdesk-cli capture --out $env:TEMP\screen2.jpg  # 再抓一张确认结果
```

- 坐标是子会话桌面的像素，**不是**控制台窗口的坐标，也不受窗口缩放影响
- `capture` 默认缩到 1280 宽；量坐标时记住这个比例，或者 `--max-width 0` 拿原图
- 找窗口不要靠猜位置：`agentdesk-cli windows` 给出 handle / pid / class / title

## 起程序

```powershell
agentdesk-cli shell --path notepad.exe
agentdesk-cli shell --path "C:\Program Files\X\X.exe" --args "--flag"
```

## 按控件操作，别猜坐标

```powershell
agentdesk-cli uia --window "登录"                        # 先摊开控件树：名字、坐标、能做什么
agentdesk-cli uia-click --name "登录"                    # 按名字点，走控件的 invoke / toggle / select
agentdesk-cli uia-set --name "用户名" --value "admin"     # 直接写值，不用点进去再打字
agentdesk-cli uia-set --name "记住我" --toggle on
agentdesk-cli uia-set --name "高级" --expand
```

写值会回读校验。报「写了但没生效」就退回 `click` 点进去 + `type`；老式对话框写完按钮还是灰的，说明它不认 UIA 写值，同样退回 `click` + `type`。

## 起了进程，能看见也能收回

```powershell
agentdesk-cli ps                      # 子会话里在跑什么（pid / 内存 / 是否受保护）
agentdesk-cli kill --name chrome      # 结束一个；同名多个默认只杀内存最大的
agentdesk-cli kill --name chrome --all
```

只动子会话内的进程。系统关键进程和 Agent 自身会被拒，`explorer` 要 `--force`。不要用它去关用户正在用的程序。

## 常见故障

| 现象 | 原因 | 怎么办 |
| --- | --- | --- |
| `ok:false` + "观看模式只读" | 用户开了观看模式 | 让用户关掉，或 `agentdesk-cli watch --off`（需要用户同意） |
| 点了没反应 | 坐标落在空处，或窗口被别的窗口挡住 | 重新 `capture` 看图，先 `windows` 确认目标窗口在最前 |
| 退出码 3 | 后台服务没运行 | 让用户启动，不要自己重启 Host |
| 退出码 4 | 没报出名字 | 设 `$env:AGENTDESK_CLIENT`，或这条命令加 `--client "Claude Code"` |
| 输入没进去 | 焦点不在目标控件上 | 先 `click` 到输入框，再 `type` |

## 边界

- 不要自己 `logoff` 或 `shutdown`：会话是用户的，注销前必须问
- 不要在子会话里操作登录、支付、删除这类不可逆动作而不确认
- 一次只做一步、每步抓图确认，比连着发十条命令更容易定位问题
