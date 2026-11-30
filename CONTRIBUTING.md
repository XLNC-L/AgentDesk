# 贡献指南

## 环境

- Windows 10 1809+ / Windows 11 **专业版或更高**（家庭版没有子会话能力，无法完整验证）
- .NET SDK 8.0+
- 建议 Visual Studio 2022 17.10+ 或 Rider（WinUI 3 的 XAML 调试体验更好）

## 本地构建

```powershell
dotnet build AgentDesk.sln -c Release
```

## 提交规范

采用 [Conventional Commits](https://www.conventionalcommits.org/)：

```
feat(session): 拉起后回查目标进程是否存活
fix(viewer): 修复 UIPI 导致的输入屏蔽失败
docs(limits): 补充通知中心缺失的实测证据
```

类型：`feat` / `fix` / `docs` / `refactor` / `test` / `chore` / `perf`。
作用域建议：`core` / `session` / `host` / `agent` / `app` / `viewer` / `docs`。

## 改动前必读

- [docs/limitations.md](docs/limitations.md)：三条结构性限制，改动不要试图绕过它们
- [docs/architecture.md](docs/architecture.md)：分层与提权边界

## 不要做的事

- 不要把提权逻辑分散到多个进程：只有 `AgentDesk.Host` 可以是管理员
- 不要在子会话里依赖 `explorer` 的完整性（通知中心、壁纸、图标缓存都是残缺的）
- 不要直接拷贝 BetterGI 的源文件，它是 GPL-3.0；参考实现可以，照抄不行

## 提交 PR

1. 一个 PR 只做一件事
2. 涉及会话层行为的改动，附上 `qwinsta` / 进程列表 / 日志片段作为证据
3. 更新 `CHANGELOG.md` 的 Unreleased 段
