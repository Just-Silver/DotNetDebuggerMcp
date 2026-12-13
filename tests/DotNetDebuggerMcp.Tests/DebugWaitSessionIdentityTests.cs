using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// debug_wait/debug_run_to 旧会话身份复核（Phase 04）：确定性纯接缝 + 原工具完整入口验收（真实会话）。
/// 等待期间会话被替换/关闭时，旧 Buffer 的停点与状态不得当作当前会话输出（旧事件不带进新会话）。
/// </summary>
public sealed class DebugWaitSessionIdentityTests
{
    [Fact]
    public void SessionReplacedText_SameInstance_NoMessage_DifferentOrClosed_PromptsRequery()
    {
        var started = new object();
        Assert.Null(DebugControlTool.SessionReplacedText(started, started)); // 同一实例：身份未变
        Assert.Contains("已被替换或关闭", DebugControlTool.SessionReplacedText(started, new object())!);
        Assert.Contains("已被替换或关闭", DebugControlTool.SessionReplacedText(started, null)!); // 已关闭
        Assert.Contains("不会带入新会话", DebugControlTool.SessionReplacedText(started, null)!);
    }

    [Fact]
    public async Task DebugWait_WaitingWhileSessionReset_ReturnsReplacedPrompt_NotOldStop()
    {
        var exe = Path.Combine(Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!, "DebugTarget.exe");
        Assert.True(File.Exists(exe), "DebugTarget.exe 不存在，请先运行 generate-testdata.ps1");

        var active = await DebugSessionService.Manager.LaunchAndAttachAsync(
            $"{exe} 1 8", timeoutSeconds: 20, ct: TestContext.Current.CancellationToken);
        try
        {
            await active.Session.ContinueAsync(TestContext.Current.CancellationToken);

            // DebugWait 的同步前缀已捕获入口会话后才进入等待（首 await = WaitForStopAsync），随后替换会话——
            // 等待结果必须作废并提示重查，不得输出旧会话停点/状态。
            var waitTask = DebugControlTool.DebugWait(
                waitSeconds: 3, outputLines: 0, contextLines: 0, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(await DebugSessionService.Manager.ForceResetAsync(TestContext.Current.CancellationToken),
                "应存在被强制重置的活动会话");

            var text = await waitTask;
            Assert.Contains("已被替换或关闭", text);
            Assert.DoesNotContain("已停下", text);          // 不得把旧会话停点当结果
            Assert.DoesNotContain("停点上下文", text);      // 不得渲染旧会话现场
        }
        finally
        {
            await DebugSessionService.Manager.ForceResetAsync(CancellationToken.None); // 幂等兜底
        }
    }
}
