using Xunit;

namespace DotNetDebugger.Session.Tests;

/// <summary>
/// 启动命令行解析/ProcessStartInfo 复用：带引号 apphost、dotnet &lt;dll&gt;、原参数/CWD 保持，
/// 以及 LaunchAndAttachAsync 的启动前/启动后回调（宿主 Startup Hook 注入的复用点）。
/// </summary>
public sealed class LaunchPlanTests
{
    [Fact]
    public void CreateLaunchPlan_QuotedAppHost_PreservesArgumentsAndDefaultsWorkingDirectory()
    {
        var exe = Path.GetFullPath(TestTarget.DebugTargetExe);

        var plan = DebugSessionManager.CreateLaunchPlan($"\"{exe}\" 3 8");

        Assert.Equal(exe, plan.StartInfo.FileName);
        Assert.Equal("3 8", plan.StartInfo.Arguments);
        Assert.Equal(Path.GetDirectoryName(exe), plan.EffectiveWorkingDirectory);
        Assert.Equal(exe, plan.TargetAssemblyPath);
        Assert.False(plan.IsDotnetHost);
        Assert.True(plan.StartInfo.RedirectStandardOutput);
        Assert.True(plan.StartInfo.RedirectStandardError);
        Assert.True(plan.StartInfo.CreateNoWindow);
    }

    [Fact]
    public void CreateLaunchPlan_AppHost_PreservesArgumentWhitespaceAndQuotes()
    {
        var exe = Path.GetFullPath(TestTarget.DebugTargetExe);

        var plan = DebugSessionManager.CreateLaunchPlan($"\"{exe}\"  a  \"b c\"");

        Assert.Equal("a  \"b c\"", plan.StartInfo.Arguments);
    }

    [Fact]
    public void CreateLaunchPlan_DotnetDll_ResolvesAssemblyAndPreservesQuotedArgument()
    {
        var dll = Path.ChangeExtension(Path.GetFullPath(TestTarget.DebugTargetExe), ".dll");

        var plan = DebugSessionManager.CreateLaunchPlan($"dotnet \"{dll}\" 1 0");

        Assert.True(plan.IsDotnetHost);
        Assert.Equal(dll, plan.TargetAssemblyPath);
        Assert.Equal($"\"{dll}\" 1 0", plan.StartInfo.Arguments);
        Assert.Equal(Path.GetDirectoryName(dll), plan.EffectiveWorkingDirectory);
        Assert.Contains("dotnet", Path.GetFileName(plan.StartInfo.FileName), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateLaunchPlan_ExplicitWorkingDirectoryAndEnvironment_Applied()
    {
        var exe = Path.GetFullPath(TestTarget.DebugTargetExe);
        var wd = Path.Combine(Path.GetTempPath(), "ddm-launch-plan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wd);
        try
        {
            var plan = DebugSessionManager.CreateLaunchPlan($"\"{exe}\" 1 0",
                workingDirectory: wd, environment: "PLAN_TEST_ENV=plan-value");

            Assert.Equal(wd, plan.EffectiveWorkingDirectory);
            Assert.Equal("plan-value", plan.StartInfo.Environment["PLAN_TEST_ENV"]);
        }
        finally
        {
            try { Directory.Delete(wd, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DotnetRelativeAssemblyDoesNotResolveAgainAgainstTheDefaultWorkingDirectory()
    {
        var dll = Path.ChangeExtension(Path.GetFullPath(TestTarget.DebugTargetExe), ".dll");
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), dll);
        var plan = DebugSessionManager.CreateLaunchPlan($"dotnet \"{relative}\"  \"kept argument\"");

        Assert.Equal($"\"{dll}\"  \"kept argument\"", plan.StartInfo.Arguments);
    }

    [Fact]
    public void ExplicitStartupHooksListDoesNotLoseAdditionalPaths()
    {
        var exe = Path.GetFullPath(TestTarget.DebugTargetExe);
        const string hooks = @"C:\Existing Hooks\one.dll;D:\Other\two.dll";
        var plan = DebugSessionManager.CreateLaunchPlan($"\"{exe}\"", environment:
            $"DOTNET_STARTUP_HOOKS={hooks}\nNEXT=ok;OTHER=yes");

        Assert.Equal(hooks, plan.StartInfo.Environment["DOTNET_STARTUP_HOOKS"]);
        Assert.Equal("ok", plan.StartInfo.Environment["NEXT"]);
        Assert.Equal("yes", plan.StartInfo.Environment["OTHER"]);
    }

    [Fact]
    public void CreateLaunchPlan_UnbalancedQuote_ReportsChineseError()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => DebugSessionManager.CreateLaunchPlan("\"C:\\missing\\app.exe 1"));

        Assert.Contains("引号", ex.Message);
    }

    [Fact]
    public async Task LaunchAndAttach_CallbacksRunBeforeStartAndWithSameProcess()
    {
        Assert.True(File.Exists(TestTarget.DebugTargetExe));

        await using var manager = new DebugSessionManager();
        var startedPid = 0;
        var configured = false;

        var active = await manager.LaunchAndAttachAsync($"{TestTarget.DebugTargetExe} 1 0",
            environment: "R1_TEST_ENV=base",
            configureStartInfo: psi =>
            {
                configured = psi.Environment["R1_TEST_ENV"] == "base";
                psi.Environment["R1_TEST_ENV"] = "callback";
            },
            onProcessStarted: process => startedPid = process.Id,
            ct: TestContext.Current.CancellationToken);

        Assert.True(configured);
        Assert.Equal(active.ProcessId, startedPid);

        await active.Session.ContinueAsync(TestContext.Current.CancellationToken);

        ProcessOutputLine[] tail = [];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            tail = [.. active.Output!.Tail(50)];
            if (tail.Any(l => l.Text.Contains("[DebugTarget] env R1_TEST_ENV=callback"))) break;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        Assert.Contains(tail, l => l.Text.Contains("[DebugTarget] env R1_TEST_ENV=callback"));
        await manager.CloseAsync(TestContext.Current.CancellationToken);
    }
}
