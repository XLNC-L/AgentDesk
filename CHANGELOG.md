# Changelog

格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [SemVer](https://semver.org/lang/zh-CN/)。

## [Unreleased]

### Added

- P0 骨架：`Core` / `Session` / `Host` / `Agent` / `App` 五层结构
- 子会话 API 封装：`WTSEnableChildSessions`、`WTSGetChildSessionId`、`WTSLogoffSession`
- 计划任务拉起器：`RunEx` + `TASK_RUN_USE_SESSION_ID`，含拉起后进程存活回查
- RDP 控件宿主：`MsRdpClient10`（CLSID `A0C63C30-...`）+ `ConnectToChildSession`
- 约束校验：子会话尺寸必须等于主屏分辨率
- 命名管道 IPC 契约与 Host 服务端

### Fixed

- 新会话刚建立时 `RunEx` 返回 `E_INVALIDARG`：改为等待会话内出现 shell 后再拉起，并重试
- 拉起"假成功"：`RunEx` 返回成功但目标进程未启动，改为回查进程存在

## [0.1.0] - 2026-11-30

### Added

- 首次可运行：创建子会话、执法 agent、输入屏蔽、注销清理
