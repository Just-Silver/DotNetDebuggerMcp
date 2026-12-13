using System.Windows;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Wpf;

/// <summary>
/// 显式接入入口。放在 <c>App.OnStartup</c>（或任意 UI 线程启动点）调用一次即可：
/// <code>this.UseSharpSightAgent();</code>
/// Agent 只监听本机命名管道，不改变应用正常启动/退出；初始化在后台完成，内部异常不会上抛到应用主流程。
/// </summary>
public static class WpfAgentExtensions
{
    public static Application UseSharpSightAgent(this Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        WpfAgentLifecycle.Start(application);
        return application;
    }

    /// <summary>
    /// Startup Hook 从后台线程探测入口：仅当 UI 线程已存在 Application 时投递初始化。
    /// 返回 false 表示尚未就绪（可再次探测），true 表示已成功排队。
    /// </summary>
    public static bool TryStartFromStartupHook() => WpfAgentLifecycle.TryStartFromStartupHook();

    /// <summary>返回 null 表示尚无 Dispatcher；返回任务时，只有该任务成功完成才表示 IPC 已发布。</summary>
    public static Task? TryStartFromStartupHookAsync(Action<string> updateStage, CancellationToken cancellationToken)
        => WpfAgentLifecycle.TryStartFromStartupHookAsync(updateStage, cancellationToken);

    /// <summary>测试/宿主主动停止 Agent（正常应用无需调用）。</summary>
    public static void StopSharpSightAgent() => WpfAgentLifecycle.Stop();
}
