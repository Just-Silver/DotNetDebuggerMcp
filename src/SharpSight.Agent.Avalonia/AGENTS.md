# SharpSight.Agent.Avalonia

Avalonia 进程内 Agent（net8.0），引用 `SharpSight.Agent.Core`。

## 结构

- 修改接入路径先读 [项目文档入口](../../docs/README.md) 的自动接入决策；Dispatcher 投递不能作为就绪证据。显式接入与 Hook 共用生命周期，不为 Hook 复制框架能力。
- `AvaloniaAgentLifecycle.cs`：显式接入与 Hook 共用的单次初始化核心（UI 线程捕获、异步 IPC、代次校验、生命周期/退出订阅释放）。
- `AvaloniaAgentTarget.cs`：`IAgentTarget` 实现（`IDisposable` 释放全局窗口订阅）、`Dispatcher.UIThread` 调度、窗口跟踪（`WindowOpened/Closed`）、AutomationPeer/命令探测。
- `AvaloniaTree.cs`：窗口/Popup 根、视觉树、过滤、节点描述。
- `AvaloniaActions.cs`：AutomationPeer、命令、控件属性、Click 路由事件及读值。点位滚轮由 `AvaloniaWheelEvent.cs` 处理。
- `AvaloniaScreenshot.cs`：`RenderTargetBitmap` 原生截图（`RenderScaling`、字节上限、`NativeControlHost` 限制）。

## 约束

- 只使用 Avalonia 公开 API；**禁止**系统输入注入（`SendInput`/`SetCursorPos`/`SetForegroundWindow`）。
- 滚轮在同一次 Dispatcher 回调中复核实际命中。路由事件返回 `Dispatched`，业务状态由调用方用 `ui_get` 或 `ui_wait` 核验。
- 所有操作经 `Dispatcher.UIThread`；不得跨线程读 `AvaloniaProperty`。
- 生命周期：启动只在 UI 线程捕获框架状态，IPC 异步就绪；停止须释放订阅，旧代次不得写新实例。未从公开桌面生命周期获得就绪证据前，后台不读取可能创建 Dispatcher 的 `Dispatcher.UIThread`。不猜测自定义生命周期。
- 写值用 `SetCurrentValue`（保留绑定）；`BindingExpressionBase.UpdateSource()` 提交；`DataValidationErrors.GetErrors` 回报校验错误。
- Avalonia 12 的 `ToggleButton` 派生自 `Button`：类型映射顺序必须 `CheckBox/RadioButton` 在 `Button` 之前。
- **不存在外部 UIA/物理输入回退**；能力边界（`NativeControlHost`、无法聚焦、命令 CanExecute=false、指针事件不支持）返回中文说明。
- `windowstate=normal` 在 Avalonia 可能激活窗口（实测），结果中标注；不自动还原最小化窗口；`focus`/`windowstate` 需 `allowForegroundChange=true`，该授权不隔离业务代码副作用。
- 修改框架调用前核对 [自动接入设计](../../docs/planning/specs/2026-12-08-startup-hook-design.md)，并回归最低支持版本；不得把 Avalonia 编译引用变成传递依赖。

## 验证

```bash
dotnet build -c Release src/SharpSight.Agent.Avalonia/SharpSight.Agent.Avalonia.csproj
dotnet test --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj -c Release -- --filter-class "DotNetDebuggerMcp.Tests.RuntimeAgentTests"
```
