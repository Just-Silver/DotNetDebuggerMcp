using System.Text.Json;
using DotNetDebuggerMcp.Services;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

public sealed class SingleFileRuntimeConfigTests
{
    [Fact]
    public void RuntimeConfigCanBeReadFromTheActualWpfBundleOnly()
    {
        var root = Environment.GetEnvironmentVariable("SHARPSIGHT_TEST_STARTUP_FIXTURES");
        if (root is null) Assert.Skip("未提供 Startup Hook 专用夹具。");
        var bundle = Path.Combine(root, "single-file", "publish", "StartupHookWpf", "release_win-x64", "WpfBindingSample.exe");
        var appHost = Path.Combine(root, "wpf8", "bin", "StartupHookWpf", "release", "WpfBindingSample.exe");
        Assert.Null(SingleFileRuntimeConfig.TryRead(appHost));
        var contents = SingleFileRuntimeConfig.TryRead(bundle);
        Assert.NotNull(contents);
        using var config = JsonDocument.Parse(contents);
        Assert.Equal("net8.0", config.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString());
    }

    [Fact]
    public void BundleWithAgentDependency_RequestsReuseWithoutClaimingInitialization()
    {
        var root = Environment.GetEnvironmentVariable("SHARPSIGHT_TEST_STARTUP_FIXTURES");
        if (root is null) Assert.Skip("未提供 Startup Hook 专用夹具。");
        var bundle = Path.Combine(root, "explicit-single-file", "publish", "AvaloniaSample", "release_win-x64", "AvaloniaSample.exe");
        var plan = StartupAgentLaunch.Preflight(StartupAgentLaunch.ResolveHookPath(), bundle);
        Assert.True(plan.CanInject);
        Assert.Contains("仅尝试复用", plan.Message);
        Assert.Contains("不代表已初始化", plan.Message);
    }
}
