# agentdesk-cli

给外部 agent（Claude Code、Codex、Cursor、自己的脚本）用的命令行入口：把点击、输入、截屏这些动作送进 AgentDesk 的子会话，全程不抢前台焦点。

控制台是给人看的，它是给程序用的。

## 前置

后台服务（`AgentDesk.Host`）要在跑，并且有子会话：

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
| `click` | `--x` `--y` `--button left\|right\|middle` | 点一下 |
| `move` | `--x` `--y` | 移动指针 |
| `wheel` | `--x` `--y` `--delta N` | 滚动，正数向上 |
| `type` | `--text "…"` | 输入文本；不给 `--text` 就读标准输入 |
| `key` | `--keys "Ctrl+S"` | 组合键 |
| `windows` | — | 列子会话的顶层窗口（handle / pid / class / title） |
| `shell` | `--path notepad.exe` `--args "…"` | 在子会话里起程序 |
| `start` | — | 让后台服务建会话 |
| `logoff` | — | 注销当前会话 |
| `shutdown` | — | 后台服务退出（先注销） |
| `watch` | `--off` | 观看模式：只读，键鼠进不去 |
| `block` | `--off` | 输入屏蔽：挡本机键鼠进子会话 |
| `env` | — | 环境自检 |

全局参数：`--client "名字"`、`--json`。

## 坐标

子会话桌面的像素坐标，左上角 `0,0`，原点跟着**主屏分辨率**（不是控制台窗口大小）。标准流程：

```powershell
agentdesk-cli capture --out shot.jpg   # 看图量位置
agentdesk-cli click --x 800 --y 520
```

`capture` 默认把图缩到 1280 宽（一张 2560 原图 PNG 五兆多，看图用不上）。要原图像素就用 `--max-width 0`，此时 `--x/--y` 应相对原图量。

## 谁在操作

控制台顶部那行显示"哪个工具、在干什么"。名字按这个顺序取，先到先得：

1. `--client "Claude Code"`
2. 环境变量 `AGENTDESK_CLIENT`
3. 环境变量指纹（`CLAUDECODE`、`CLAUDE_CODE_*`、`CODEX_*`、`CURSOR_*`、`CLINE_*`、`WINDSURF_*`、`TRAE_*`、`CODEBUDDY_*`、`AIDER_*`、`GEMINI_CLI`、`OPENCODE`、`KIRO_*`）
4. 父进程链的进程名（`claude`、`codex`、`Cursor`、`Windsurf`、`Trae`、`Qoder`、`Antigravity`、`CodeBuddy`、`Kiro`、`Aider`、`gemini`、`opencode`、`copilot`；`node`/`python`/`pwsh`/`cmd`/`Code.exe` 这类壳子会跳过继续往上找，最多 6 层）

**四级都没认出来时，动手的命令直接不执行**，退出码 `4`，并告诉你三种署名方式。这条是故意的：控制台顶部要写"谁在操作"，与其显示一个没意义的占位名，不如让调用方把名字说清楚。

觉得规定太死可以 `--anonymous`，它会以"匿名调用方"的身份执行，控制台照样显示得出来。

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
