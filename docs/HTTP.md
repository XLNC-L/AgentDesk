# 给非 C# 调用方的 HTTP 口

命令行和 MCP 之外，后台服务还开了一个环回 HTTP 口，curl、Python、网页里的 `fetch` 都能直接用，命令集和命令行完全一样。

## 地址和令牌

后台服务起来后写在 `%LOCALAPPDATA%\AgentDesk\http.endpoint`：

```json
{"port":8765,"token":"A9051165380660BBF94ED22C1C8D8947"}
```

```powershell
$ep = Get-Content "$env:LOCALAPPDATA\AgentDesk\http.endpoint" | ConvertFrom-Json
$ep.baseUrl   # http://127.0.0.1:8765
```

端口从 8765 往后试，被占用就换下一个（最多 10 个）。只绑 `127.0.0.1`，外部访问不到。

令牌可以放在查询串 `?token=…`，也可以放请求头 `X-AgentDesk-Token`。令牌每次服务重启都会变。

## 先看清单

```powershell
curl http://127.0.0.1:8765/
```

返回的是自描述 JSON：怎么鉴权、坐标怎么换算、行为规矩、每个命令的参数示例。换一个不熟悉这台机器的 AI 接手时，让它先读这个。

## 调一个命令

命令挂在 `/api/<命令>` 下。名字就是命令行里的短名：`status` / `capture` / `windows` / `uia` / `uia-click` / `uia-set` / `click` / `drag` / `move` / `wheel` / `type` / `key` / `clipboard-get` / `clipboard-set` / `pushFile` / `pull` / `shell` / `window` / `wait-uia` / `annotated` / `ps` / `kill` / `job-run` / `job-list` / `job-output` / `job-cancel` / `display` / `takeover` / `lease` / `occupant` / `audit` / `watchMode` / `keep-awake` / `watchdog` / `logoff` / `start`。

整份清单以 `GET /` 的自描述为准：名字有增删时那里先变，这份文档跟它对齐。

```powershell
# 会话状态
curl "http://127.0.0.1:8765/api/status?token=$($ep.token)"

# 点击（POST，body 就是参数）
curl -X POST "http://127.0.0.1:8765/api/click?token=$($ep.token)" `
     -H "X-AgentDesk-Client: my-agent" `
     -d '{"x":300,"y":300}'

# 启动程序并等它退出
curl -X POST "http://127.0.0.1:8765/api/shell?token=$($ep.token)" `
     -d '{"path":"cmd.exe","arguments":"/c echo hi","waitMs":4000}'
```

返回就是 Host 的原始响应：

```json
{"ok":true,"message":"已点击 (300,300) → 「无标题 - Notepad」"}
```

`ok=false` 时 `message` 已经写了原因和下一步，直接照它说的做。

## 和命令行的几处差异

| 命令行 | HTTP |
| --- | --- |
| `--x` / `--y` | `x` / `y` |
| `--wait 3000` | `waitMs: 3000` |
| `--allow-dangerous` | `allowDangerous: true` |
| `--client "名字"` | 请求头 `X-AgentDesk-Client: 名字`，或 `?client=名字` |
| `rightclick` / `doubleclick` | 同名接口，服务自己补上 `button` / `clicks` |
| `--force`（window close） | `force: true`，标题带 `*` 时不传就拒关 |

不带名字就记成「HTTP 调用方」，控制台顶部照样显示得出来。

## 出错时

| 情况 | 返回 |
| --- | --- |
| 没带令牌 / 令牌过期 | `401`，`message` 里给出正确地址格式和令牌文件位置 |
| 命令不存在 | `400`，`message` 里列出所有可用命令 |
| body 不是合法 JSON | `400`，`message` 带解析错误 |
| 服务在跑但会话没起 | `200` + `ok:false`，`message` 让你去点「启动并连接」 |
