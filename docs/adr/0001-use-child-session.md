# ADR 0001：用子会话而不是隐藏桌面

- 状态：已接受
- 日期：2026-11-30

## 背景

需要一个"agent 在后台操作 Windows，不抢前台焦点和鼠标"的载体。候选路线：

1. 隐藏 Win32 桌面（`CreateDesktop` + `SetThreadDesktop`）
2. 留在原桌面，UIA + 窗口消息驱动
3. Windows 子会话（child session）
4. 虚拟机 / Windows Sandbox

## 决策

选 **3. Windows 子会话**。

## 理由

- **真实输入**：子会话有自己的输入队列，`SendInput`、`ClipCursor`、窗口激活都是真的，拖拽和全局快捷键可用。隐藏桌面路线做不到这些——很多应用和应用框架会忽略消息注入。
- **零硬件成本**：不需要虚拟化。虚拟机方案虽然隔离更彻底，但跨越了"本机"边界，agent 看不到用户的真实文件与已装软件。
- **系统原生**：`ConnectToChildSession` 是微软公开 API，不是补丁或注入。

## 代价（已接受）

- 需专业版以上，家庭版不可用
- 每用户同时只能一个子会话
- 同一用户 profile 带来三个副作用：图标缓存对刷、壁纸铺不满、通知中心缺失（见 [limitations](../limitations.md)）

## 备选方案何时更合适

- 需要多实例并行 → 虚拟机或 RDPWrap 多会话
- 只需要读界面、不需要真实输入 → 隐藏桌面 + UIA 更轻
- 需要绝对安全边界（执行不可信代码）→ 虚拟机或 Sandbox

## 参考

- [Child Sessions - Microsoft Learn](https://learn.microsoft.com/windows/win32/termserv/child-sessions)
- BetterGI 的桌面分身实现（同路线，GPL-3.0，仅作参考未拷贝）
