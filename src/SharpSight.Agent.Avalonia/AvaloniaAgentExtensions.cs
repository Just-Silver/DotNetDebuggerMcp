using Avalonia;

namespace SharpSight.Agent.Avalonia;

/// <summary>
/// 显式接入入口，放在 AppBuilder 链上：
/// <code>BuildAvaloniaApp().UseSharpSightAgent()</code>
/// 只监听本机命名管道；初始化在后台完成，内部异常不会上抛到应用主流程。
/// </summary>
public static class AvaloniaAgentExtensions
{
    public static AppBuilder UseSharpSightAgent(this AppBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AfterSetup(_ =>
        {
            if (Application.Current is { } application) AvaloniaAgentLifecycle.Start(application);
        });
    }

    /// <summary>
    /// Startup Hook 从后台线程探测入口：已确认框架创建了桌面窗口后投递初始化。
    /// 返回 false 表示尚未就绪（可再次探测），true 表示已成功排队。
    /// </summary>
    public static bool TryStartFromStartupHook() => AvaloniaAgentLifecycle.TryStartFromStartupHook();

    /// <summary>返回 null 表示尚无可用桌面 Dispatcher；任务结果区分 IPC 发布、失败和取消。</summary>
    public static Task? TryStartFromStartupHookAsync(Action<string> updateStage, CancellationToken cancellationToken)
        => AvaloniaAgentLifecycle.TryStartFromStartupHookAsync(updateStage, cancellationToken);

    /// <summary>测试/宿主主动停止 Agent（正常应用无需调用）。</summary>
    public static void StopSharpSightAgent() => AvaloniaAgentLifecycle.Stop();
}
