# SharpSight.Agent.Wpf

WPF 应用进程内运行时 Agent，供 `DotNetDebuggerMcp` 的 `ui_*` / `screenshot` 使用。

```bash
dotnet add package SharpSight.Agent.Wpf --version 0.2.0
```

```csharp
using SharpSight.Agent.Wpf;

protected override void OnStartup(StartupEventArgs e)
{
    base.OnStartup(e);
    this.UseSharpSightAgent();   // 仅监听本机命名管道
}
```

接入后 `ui_find/ui_action/ui_input/ui_get/ui_wait` 优先走进程内视觉树/绑定/命令/路由事件，
`ui_input` 通过 `BindingExpression.UpdateSource()` 提交绑定（不依赖失焦），窗口/控件截图使用
`RenderTargetBitmap` 原生离屏渲染（遮挡/非前台/最小化可截）。不移动系统光标、不切换前台。

已知边界：`HwndHost` 原生子表面可能为空白；`windowstate=normal` 可能激活窗口；目标被 CLR 调试器暂停时
Agent 不响应（工具会提示先 `debug_continue`）。
