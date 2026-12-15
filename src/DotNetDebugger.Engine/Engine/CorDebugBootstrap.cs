using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ClrDebug;

namespace DotNetDebugger.Engine.Engine;

/// <summary>结果：引导产物（CorDebug + 目标进程信息）。Process 为 DebugActiveProcess 直接返回的进程对象
/// （无则 null）：门控启动下 CreateProcess 回调要到运行时放行后才投递，引导方直接采用返回值可免去等回调的轮询。</summary>
public sealed record BootstrapResult(CorDebug CorDebug, int ProcessId, CorDebugProcess? Process = null)
{
    // 已附加的接口必须先交给泵管理，再报告放行或清理失败。
    internal string? StartupError { get; set; }
}

/// <summary>
/// 手动引导序列（research/06 §7 Manual 模式 + spike 实测）：
/// - Attach：EnumerateCLRs → CreateVersionStringFromModule → CreateDebuggingInterfaceFromVersionEx
///   → Initialize → SetManagedHandler → DebugActiveProcess
/// - Launch：CreateProcessForLaunch(suspend) → GetStartupNotificationEvent → ResumeProcess → 等 CLR 就绪
///   → EnumerateCLRs → ... → DebugActiveProcess → SetEvent(continue) → CloseCLREnumeration/CloseResumeHandle
/// </summary>
public static class CorDebugBootstrap
{
    /// <summary>附加到已运行进程。</summary>
    public static BootstrapResult Attach(DbgShim dbgshim, int pid, CorDebugManagedCallback handler)
    {
        var clrs = dbgshim.EnumerateCLRs(pid);
        try
        {
            if (clrs.Items.Length == 0)
                throw new InvalidOperationException($"目标进程 {pid} 未加载 .NET CLR（可能启动过早或非 .NET 进程）");
            var clr = clrs.Items[0];
            var version = dbgshim.CreateVersionStringFromModule(pid, clr.Path);
            var corDebug = dbgshim.CreateDebuggingInterfaceFromVersionEx(
                CorDebugInterfaceVersion.CorDebugVersion_4_0, version);
            CorDebugProcess? process = null;
            try
            {
                corDebug.Initialize();
                corDebug.SetManagedHandler(handler);
                process = corDebug.DebugActiveProcess(pid, win32Attach: false);
            }
            catch
            {
                // 已建接口未成功附加：仅此时对未进入附加态的 corDebug 收尾；收尾失败不掩盖原始错误。
                try { corDebug.Terminate(); } catch { /* 收尾失败不掩盖原始附加错误 */ }
                throw;
            }
            return new BootstrapResult(corDebug, pid, process);
        }
        finally
        {
            dbgshim.CloseCLREnumeration(clrs);
        }
    }

    /// <summary>以挂起方式启动新进程并附加（早期断点能力，CLR 启动前可设断点）。</summary>
    public static BootstrapResult Launch(DbgShim dbgshim, string commandLine, CorDebugManagedCallback handler,
        int timeoutMs = 15000, string? workingDirectory = null)
    {
        var proc = dbgshim.CreateProcessForLaunch(commandLine, bSuspendProcess: true,
            lpCurrentDirectory: workingDirectory ?? Directory.GetCurrentDirectory());
        try
        {
            using var ready = new SafeWaitHandle(dbgshim.GetStartupNotificationEvent(proc.ProcessId), ownsHandle: true);
            dbgshim.ResumeProcess(proc.ResumeHandle);
            // 等 CLR 启动通知（可超时）
            var started = NativeMethods.WaitForSingleObject(ready, timeoutMs);
            if (started == -1) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            if (started != 0)
                throw new TimeoutException($"等待目标进程 {proc.ProcessId} CLR 启动超时（{timeoutMs}ms）");

            var clrs = dbgshim.EnumerateCLRs(proc.ProcessId);
            BootstrapResult? result = null;
            try
            {
                if (clrs.Items.Length == 0)
                    throw new InvalidOperationException($"目标进程 {proc.ProcessId} 未加载 .NET CLR");
                var clr = clrs.Items[0];
                var version = dbgshim.CreateVersionStringFromModule(proc.ProcessId, clr.Path);
                var corDebug = dbgshim.CreateDebuggingInterfaceFromVersionEx(
                    CorDebugInterfaceVersion.CorDebugVersion_4_0, version);
                CorDebugProcess? process = null;
                try
                {
                    corDebug.Initialize();
                    corDebug.SetManagedHandler(handler);
                    process = corDebug.DebugActiveProcess(proc.ProcessId, win32Attach: false);
                }
                catch
                {
                    try { corDebug.Terminate(); } catch { /* 收尾失败不掩盖原始附加错误 */ }
                    throw;
                }

                result = new BootstrapResult(corDebug, proc.ProcessId, process);
                return result;
            }
            finally
            {
                // 枚举关闭会销毁继续事件句柄，附加失败时也须先唤醒目标。
                string? signalError;
                try { signalError = SignalContinueEvents(clrs, proc.ProcessId); }
                catch (Exception ex) { signalError = $"目标进程 {proc.ProcessId} 的 CLR 继续启动事件信号异常：{ex.Message}"; }
                try { dbgshim.CloseCLREnumeration(clrs); }
                catch (Exception ex) { signalError ??= $"关闭 CLR 枚举失败：{ex.Message}"; }
                if (result is not null) result.StartupError = signalError;
                else if (signalError is not null) System.Diagnostics.Debug.WriteLine(signalError);
            }
        }
        finally
        {
            dbgshim.CloseResumeHandle(proc.ResumeHandle);
        }
    }

    /// <summary>信号枚举中各运行时的继续启动事件，返回首个信号失败信息（全成功/无事件可信号为 null）。
    /// Zero/INVALID_HANDLE_VALUE 表示无事件可信号（与 dbgshim 内部的守卫一致），跳过。</summary>
    private static string? SignalContinueEvents(EnumerateCLRsResult clrs, int pid)
    {
        string? error = null;
        foreach (var item in clrs.Items)
        {
            var handle = item.Handle;
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) continue;
            if (!NativeMethods.SetEvent(handle) && error is null)
                error = $"目标进程 {pid} 的 CLR 继续启动事件 SetEvent 失败（Win32 错误 {Marshal.GetLastWin32Error()}）";
        }
        return error;
    }
}

/// <summary>dbgshim 引导用到的少量 Win32（WaitForSingleObject/SetEvent）。</summary>
internal static class NativeMethods
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int WaitForSingleObject(SafeWaitHandle hHandle, int dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetEvent(IntPtr hEvent);
}
