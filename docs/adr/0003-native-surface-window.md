# ADR 0003：画面用独立顶层窗口承载 RDP 控件

- 状态：已采纳
- 日期：2026-11-30

## 背景

控制台是 WinUI 3。需要把子会话的桌面**原生**显示在控制台窗口里，不经过抓屏和图片传输。
最直觉的做法是把 RDP ActiveX 控件的 HWND `SetParent` 进 WinUI 的 `SurfaceHost`。

## 试过且失败的方案

| 做法 | 结果 |
| --- | --- |
| `SetParent` 到 WinUI 3 窗口内 | 画面全黑 |
| 去掉 `WS_EX_TRANSPARENT` 后再 `SetParent` | 仍全黑 |
| 提升 z-order（`SetWindowPos` 到 `HWND_TOP`） | 仍全黑 |
| `SetParent` 到顶层 `Form` 内 | 仍全黑 |
| `SWP_NOZORDER` 复提升 | 仍全黑 |

用 `PrintWindow(hwnd, dc, 2)` 能抓到控件的真实像素——说明控件在正常解码绘制，
**被 WinUI 的 DirectComposition 合成层整块盖住**。这是 WinUI 3 的结构性限制，换参数绕不过去。

## 决定

画面交给一个独立进程的**无边框顶层窗口**（`AgentDesk.Surface.exe`）：

1. 窗口样式 `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`，`ShowInTaskbar=false`，owner 设为控制台 HWND（`GWL_HWNDPARENT`），因此永远贴在控制台上方但不抢激活、不进 Alt+Tab。
2. 控制台按屏幕坐标把它精确摆到画面区上方（`WM_APP_BOUNDS`），并用 `CreateRoundRectRgn`+`SetWindowRgn` 裁 16 px 圆角，视觉上和 WinUI 的圆角卡片严丝合缝。
3. 显隐走 `WM_APP_VISIBLE` → `ShowWindow(SW_SHOWNOACTIVATE / SW_HIDE)`，暂停预览时整块消失，不留残影。

## 输入怎么回到子会话

画面是独立窗口，鼠标落在它身上，控制台收不到。两条弯路都试过：

- 跨进程 `WS_EX_TRANSPARENT`：对真实点击无效。
- `WM_NCHITTEST` 返回 `HTTRANSPARENT`：只对同线程窗口有效；实测 `SendMessage(hwnd, WM_NCHITTEST)` 返回 -1，真实点击仍被吃掉。

最终由画面进程自己接：给控件及**所有子窗口**挂 `WNDPROC`（`OldProcs` 字典 + 静态委托防 GC），
先换算坐标交给转发器，再原样 `CallWindowProc` 往下传，控件本身的渲染不受影响。

## 顺带修掉的延迟

最初每条鼠标移动都在窗口过程里 `new IpcClient().Send()`：建连 + 等 Host 转发到 Agent + 等回执，
整条 RDP 绘制线程被一起卡住。现在：

- 画面进程侧一个后台线程 + 一条长连接，移动指令只保留最新坐标；
- IPC 服务端一条连接可连续跑多条命令，并支持 `noReply`（高频输入不回执）；
- `agentMove` / `agentWheel` 不落日志。

## 代价

- 画面必须在"顶层窗口"里，控制台内容的 z 序不能盖住它：状态卡、徽标这类浮层只能放在画面区之外或缩小到不重叠。
- 画中画模式下那块小窗也是顶层窗口，所以「恢复原样」按钮必须放在小窗标题栏（不重叠区域），不能压在画面上。
- 子会话仍只有一个 RDP 客户端名额，画面连接由控制台独占，Host 不再持连接。
