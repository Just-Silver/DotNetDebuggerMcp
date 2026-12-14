using DotNetDebugger.Engine.Models;
using DotNetDebugger.Session;

namespace DotNetDebuggerMcp.DebugCli;

internal static class DebugCliRunner
{
    public static async Task<int> RunAsync(string commandLine, int methodToken, int ilOffset,
        string? workingDirectory, int timeoutSeconds, CancellationToken ct)
    {
        await using var manager = new DebugSessionManager();
        try
        {
            var directory = workingDirectory ?? "";
            var plan = DebugSessionManager.CreateLaunchPlan(commandLine, directory);
            var module = TargetModuleName(plan);
            var timeout = TimeSpan.FromSeconds(timeoutSeconds);
            var active = await manager.LaunchAndAttachAsync(commandLine, timeoutSeconds, directory, ct: ct);
            Console.WriteLine($"已附加: {module} (pid={active.ProcessId})");

            var breakpoint = await active.Session.SetBreakpointAsync(module, methodToken, ilOffset, ct: ct);
            Console.WriteLine(breakpoint.IsBound
                ? $"断点已设（已绑定）: [{breakpoint.Id}] {breakpoint}"
                : $"断点已登记（待绑定，模块加载后自动绑定）: [{breakpoint.Id}] {breakpoint}");
            await active.Session.ContinueAsync(ct);
            var stop = await active.Buffer.WaitForStopAsync(timeout, ct);
            if (stop is null || stop.BreakpointId != breakpoint.Id)
            {
                Console.Error.WriteLine($"未命中断点 [{breakpoint.Id}]（目标状态 {active.Buffer.CurrentState}，等待上限 {timeoutSeconds}s）。");
                return 1;
            }

            Console.WriteLine($"断点命中: bp={breakpoint.Id} thread={stop.ThreadId} top={stop.TopFrame}");
            await WriteFrameAsync(active, stop.ThreadId, ct);
            await active.Session.RemoveBreakpointAsync(breakpoint.Id, ct);
            await ContinueToExitAsync(active, timeout, ct);
            Console.WriteLine("完成");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"调试失败: {ex.Message}");
            return 1;
        }
    }

    private static string TargetModuleName(LaunchTargetPlan plan)
    {
        var path = plan.TargetAssemblyPath ?? plan.ExecutablePath;
        var managedAssembly = Path.ChangeExtension(path, ".dll");
        return Path.GetFileName(File.Exists(managedAssembly) ? managedAssembly : path);
    }

    private static async Task WriteFrameAsync(ActiveDebugSession active, int threadId, CancellationToken ct)
    {
        var frames = await active.Session.GetStackFramesAsync(threadId, ct);
        Console.WriteLine($"调用栈（{frames.Count} 帧）:");
        foreach (var frame in frames.Take(10)) Console.WriteLine($"  {frame.FrameIndex}: {frame.Location}");

        var variables = await active.Session.GetVariablesAsync(threadId, ct);
        Console.WriteLine("局部变量/参数:");
        foreach (var (scope, list) in variables)
            foreach (var variable in list)
                Console.WriteLine($"  [{scope}] {variable.Name ?? $"slot{variable.Slot}"} = {variable.Value.Display}");
    }

    private static async Task ContinueToExitAsync(ActiveDebugSession active, TimeSpan timeout, CancellationToken ct)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSnapshot(DebugSessionState state, DotNetDebugger.Session.Models.StopContext? _)
        {
            if (state == DebugSessionState.Exited) exited.TrySetResult();
        }

        active.Buffer.SnapshotChanged += OnSnapshot;
        try
        {
            await active.Session.ContinueAsync(ct);
            Console.WriteLine("已恢复执行，等待进程退出...");
            await exited.Task.WaitAsync(timeout, ct);
        }
        finally
        {
            active.Buffer.SnapshotChanged -= OnSnapshot;
        }
    }
}
