# Changelog

格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [SemVer](https://semver.org/lang/zh-CN/)。

## [Unreleased]

### Added

- P0 骨架：`Core` / `Session` / `Host` / `Agent` / `App` 五层结构
- 子会话 API 封装：`WTSEnableChildSessions`、`WTSGetChildSessionId`、`WTSLogoffSession`
- 计划任务拉起器：`RunEx` + `TASK_RUN_USE_SESSION_ID`，含拉起后进程存活回查
- RDP 控件宿主：`MsRdpClient10`（CLSID `A0C63C30-...`）+ `ConnectToChildSession`
- 约束校验：子会话尺寸必须等于主屏分辨率
- 环回 TCP + 令牌的命令通道（`host.endpoint` 端点文件发现，退出即删）
- Agent 通道：Agent 反向连 Host，握手校验令牌，Host 侧 `agent*` 命令转发
- Agent 的"手和眼"：会话内整屏 `BitBlt` 抓图、`EnumWindows` 枚举窗口、`SendInput` 移动/点击/文本/组合键、`CreateProcess` 启动程序

### Fixed

- 新会话刚建立时 `RunEx` 返回 `E_INVALIDARG`：改为等待会话内出现 shell 后再拉起，并重试
- 拉起"假成功"：`RunEx` 返回成功但目标进程未启动，改为回查进程存在
- RDP 控件的 `Connected` 是 VT_I4 不是 VT_BOOL，按布尔判断会永远等待超时
- `SmartSizing` 属于 `AdvancedSettings*`，设在控件本身会报 `DISP_E_UNKNOWNNAME`；改为逐项 try/catch + `AdvancedSettings7 → 2` 回退
- 提权进程的命名管道挡住普通权限客户端（`Access to the path is denied`），IPC 改为环回 TCP + 令牌
- `ShellExecuteEx` 在子会话内抛 `Operation is not valid due to the current state of the object`，启动程序改用 `CreateProcess`

## [0.1.0] - 2026-11-30

### Added

- 首次可运行：创建子会话、执法 agent、输入屏蔽、注销清理
