# ADR 0002：RDP 画面与 agent 帧流分离

- 状态：已接受
- 日期：2026-11-30

## 背景

子会话的画面有两种获取方式：

1. 读 RDP 控件窗口的画面（`PrintWindow` / 窗口截图）
2. 在子会话内用 WGC（Windows Graphics Capture）或 DXGI Desktop Duplication 抓原始帧

## 决策

**人看用 RDP 画面，agent 看用会话内抓帧。两条通道分开，不复用。**

## 理由

- RDP 画面经过编码压缩，有彩色伪影和运动模糊。人眼看没问题，但 agent 做 OCR、图标匹配、像素比对时误差明显。
- RDP 画面有额外延迟（编码 + 网络环回 + 解码），实时观察可以接受，闭环控制不行。
- `PrintWindow` 在窗口被遮挡、最小化、跨会话时行为不稳定（取决于 DWM 是否合成该窗口）。
- 会话内抓帧没有这些损耗，且能拿到光标、多显示器、脏矩形等元信息。

## 实现约束

- `AgentDesk.Viewer`（人看的窗口）宿主 `MsRdpClient10` ActiveX，只负责显示与人工接管
- `AgentDesk.Agent`（会话内 daemon）负责抓帧，经共享内存或命名管道推给 Host/App
- 两者互不依赖：即使 RDP 连接断开，只要子会话还在，agent 仍能抓帧

## 后果

- WinUI 3 不需要宿主 ActiveX（它没有 `WindowsFormsHost`）：人看的窗口用独立 Win32/WPF 窗口承载，主界面只嵌入帧流
- P0 阶段先用 RDP 画面做人工观察，P1 接入帧流后切换
