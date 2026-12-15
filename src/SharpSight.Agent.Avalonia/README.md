# SharpSight.Agent.Avalonia

供 `DotNetDebuggerMcp` 的 `ui_*` / `screenshot` 使用的进程内 Agent。项目需自行引用 Avalonia；Agent 的编译基线为 11.3.0，同一个包用于 11.3+ 和 12.x，不安装或替换目标项目的 Avalonia。

```bash
dotnet add package SharpSight.Agent.Avalonia --version 0.2.0
```

```csharp
using SharpSight.Agent.Avalonia;

public static AppBuilder BuildAvaloniaApp()
    => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .UseSharpSightAgent();
```

接入后 `ui_find/ui_action/ui_input/ui_get/ui_wait` 优先走进程内视觉树/绑定/命令/路由事件，
`ui_input` 通过 `BindingExpression.UpdateSource()` 提交绑定，截图使用 `RenderTargetBitmap`
原生离屏渲染（遮挡/非前台/最小化可截）。不移动系统光标、不切换前台。

已知边界：`NativeControlHost` 原生子表面可能为空白；
`windowstate=normal` 实测可能激活窗口；目标被 CLR 调试器暂停时工具会提示先 `debug_continue`。
