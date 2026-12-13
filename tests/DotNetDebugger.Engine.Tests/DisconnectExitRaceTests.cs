using System.Diagnostics;
using ClrDebug;
using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Session;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 「继续后立刻断开」的目标退出竞态回归：毫秒级目标在 Continue 后自然退出，而 ExitProcess 回调尚未被命令泵派发——
/// 此时 Stop/Detach 会给出 TERMINATED/E_ACCESSDENIED/NOT_SYNCHRONIZED，引擎必须按「目标已退出、无可断开对象」
/// 处理，不得谎报「断开失败」。反复循环提高复现概率（CI/慢机器实录）。
/// </summary>
public sealed class DisconnectExitRaceTests
{
    [Fact]
    public async Task 继续后立刻断开_目标退出竞态不误报失败()
    {
        var exe = TestPaths.DebugTargetExe;
        for (var i = 0; i < 25; i++)
        {
            var psi = new ProcessStartInfo(exe, "1 0")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("启动失败");
            var lines = new List<string>();
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (lines) lines.Add(e.Data); };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var shim = DbgShimLoader.Load();
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            PSTARTUP_CALLBACK cb = (_, _, _) => tcs.TrySetResult(true);
            var token = shim.RegisterForRuntimeStartup(process.Id, cb);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            try { shim.TryUnregisterForRuntimeStartup(token); } catch { }

            var session = await DebugSession.AttachAsync(process.Id, null, TestContext.Current.CancellationToken);
            try
            {
                await session.ContinueAsync(TestContext.Current.CancellationToken);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline)
                {
                    lock (lines)
                        if (lines.Any(l => l.Contains("env R1_TEST_ENV"))) break;
                    await Task.Delay(10, TestContext.Current.CancellationToken);
                }
                await session.DisconnectAsync(TestContext.Current.CancellationToken);
            }
            catch (Exception ex)
            {
                try { await session.DisposeAsync(); } catch { }
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new InvalidOperationException($"第 {i} 轮「继续后立刻断开」失败：{ex.Message}", ex);
            }
            await session.DisposeAsync();
            process.WaitForExit(5000);
            try { if (!process.HasExited) process.Kill(); } catch { }
        }
    }
}
