# SharpSight.Agent.Wpf

WPF 进程内 Agent（net8.0-windows，`UseWPF`），引用 `SharpSight.Agent.Core`。

## 结构

- 修改接入路径先读 [项目文档入口](../../docs/README.md) 的自动接入决策；Dispatcher 投递不能作为就绪证据。显式接入与 Hook 共用生命周期，不为 Hook 复制框架能力。
- `WpfAgentLifecycle.cs`：显式接入与 Hook 共用的单次初始化核心（UI 线程捕获、异步 IPC、代次校验、退出订阅释放）。
- `WpfAgentTarget.cs`：`IAgentTarget` 实现、Dispatcher 调度、节点注册表、UIA 风格类型/能力/命令探测。
- `WpfTree.cs`：窗口/弹窗根、视觉树遍历、过滤、节点描述、`UpdateLayout`。
- `WpfActions.cs`：AutomationPeer/命令/控件属性/路由事件；写值 + `BindingExpression.UpdateSource()`；`ui_get`。
- `WpfScreenshot.cs`：`RenderTargetBitmap` 原生截图（DPI/缩放/字节上限/HwndHost 限制）。

## 约束

- 只使用 WPF 公开 API；**禁止** `SendInput`/`SetCursorPos`/`SetForegroundWindow`/`FlaUI.Core.Input`（静态护栏 `scripts/verify-source-guards.ps1` 扫描 `src/` 盯防回潮）。
- `raise-click` 只派发 Click 路由事件。路由事件返回 `Dispatched`，业务状态由调用方用 `ui_get` 或 `ui_wait` 核验。
- 所有树/动作/截图方法只在 UI 线程执行（Core 经 `RunOnUiAsync` 调度）；不得在非 UI 线程读 `Window`/DP。
- 生命周期：启动只在 UI 线程同步捕获框架状态，IPC 就绪异步完成，不得阻塞业务 UI；`StopSharpSightAgent()` 默认只发出停止并异步收尾，不在 UI 线程等待连接/回调，`Application.Exit`/`ProcessExit` 路径才做有界同步清理。每次启动是独立代次，迟到的标题刷新/启动完成必须自校验，不能写新实例。重复启停在本 ALC 内幂等；跨 ALC（显式 NuGet 与 Startup Hook）由 Hook 的让出策略与 Core 的实例身份约束处理，框架层不自行跨 ALC 加锁。
- 写值用 `SetCurrentValue`（保留绑定），不要用 `SetValue`（会替换绑定）；`PasswordBox.Password` 不是 DP，无法提交绑定。
- **不存在外部 UIA/物理输入回退**；能力边界（`HwndHost`、无法聚焦、命令 CanExecute=false、指针事件不支持）返回中文说明。
- `windowstate=normal` 可能激活窗口，结果中标注；`focus`/`windowstate` 需 `allowForegroundChange=true`，该授权不隔离业务代码副作用。

## 验证

```bash
dotnet build -c Release src/SharpSight.Agent.Wpf/SharpSight.Agent.Wpf.csproj
dotnet test --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj -c Release -- --filter-class "DotNetDebuggerMcp.Tests.RuntimeAgentTests"
```
