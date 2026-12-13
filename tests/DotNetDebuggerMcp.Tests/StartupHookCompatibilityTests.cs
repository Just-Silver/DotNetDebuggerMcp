using System.Diagnostics;
using DotNetDebuggerMcp.Services;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// SH-F03 真实进程验收：当前框架 Agent 已安装但未初始化、显式接入与 Hook 并发、只声明 Core、
/// 显式 IPC 失败时，Hook 的复用/让出/冲突判断必须与可观察的 IPC 和加载上下文一致。
/// 只绑定发现文件、真实握手业务调用、诊断记录和目标进程自报的加载上下文快照，不绑定源码文案。
/// </summary>
[Collection("AppServices")]
public sealed class StartupHookCompatibilityTests
{
    private const string Wpf = "Wpf";
    private const string Avalonia = "Avalonia";

    [Theory]
    [InlineData("StartupHookReferencedWpf", "ShF03.WpfReferenced.exe", Wpf)]
    [InlineData("StartupHookReferencedAvalonia", "ShF03.AvaloniaReferenced.exe", Avalonia)]
    public async Task InstalledFrameworkAgentWithoutExplicitInitialization_IsReusedByHook(
        string project, string exe, string framework)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var run = Start(project, exe, "passive");
        var instance = await WaitReadyAsync(run, ct);

        // 真实握手 + 一次业务请求：证明复用后的实例确实在 IPC 上服务，而不只是留下 ready 文件。
        var find = await AgentClient.InvokeAsync<AgentFindResult>(instance, AgentProtocol.MethodFind,
            new AgentFindRequest(null, null, null, null, 5, 0, null, AllRoots: true), 8, ct);
        Assert.NotNull(find);

        var entries = await SnapshotAsync(run, ct);
        AssertRealInstance(instance, entries, framework, adapterInApplicationContext: true);
        Assert.DoesNotContain("explicit-init-requested", ReadFixtureLog(run));
    }

    [Theory]
    [InlineData("StartupHookReferencedWpf", "ShF03.WpfReferenced.exe", Wpf)]
    [InlineData("StartupHookReferencedAvalonia", "ShF03.AvaloniaReferenced.exe", Avalonia)]
    public async Task ExplicitInitializationTogetherWithHook_YieldsSingleAgentWithoutSecondLoad(
        string project, string exe, string framework)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var run = Start(project, exe, "explicit");
        var instance = await WaitReadyAsync(run, ct);
        await AgentClient.InvokeAsync<AgentFindResult>(instance, AgentProtocol.MethodFind,
            new AgentFindRequest(null, null, null, null, 5, 0, null, AllRoots: true), 8, ct);

        Assert.Single(AgentDiscovery.Enumerate(run.Directory), i => i.Pid == run.Process.Id);
        var entries = await SnapshotAsync(run, ct);
        AssertRealInstance(instance, entries, framework, adapterInApplicationContext: true);
        Assert.Contains("explicit-init-requested", ReadFixtureLog(run));
    }

    [Theory]
    [InlineData("StartupHookCoreOnlyWpf", "ShF03.WpfCoreOnly.exe", Wpf)]
    [InlineData("StartupHookCoreOnlyAvalonia", "ShF03.AvaloniaCoreOnly.exe", Avalonia)]
    public async Task CoreOnlyReference_IsNotMistakenForExplicitAgent(
        string project, string exe, string framework)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var run = Start(project, exe, "core-only");
        var instance = await WaitReadyAsync(run, ct);
        await AgentClient.InvokeAsync<AgentFindResult>(instance, AgentProtocol.MethodFind,
            new AgentFindRequest(null, null, null, null, 5, 0, null, AllRoots: true), 8, ct);

        var entries = await SnapshotAsync(run, ct);
        // 只声明 Core 不是显式接入：应搭配随载荷分发的适配器，但不得再加载第二份应用 Core。
        AssertRealInstance(instance, entries, framework, adapterInApplicationContext: false);
    }

    [Fact]
    public async Task CoreOnlyReferenceWithDifferentCoreBinary_IsUnsupportedWithoutReplacingCore()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Fixtures();
        var exe = Path.Combine(root, "mismatch", "bin", "StartupHookCoreOnlyMismatchWpf", "release",
            "ShF03.WpfCoreMismatch.exe");
        await using var run = StartAt(exe, "core-only");

        var deadline = DateTime.UtcNow.AddSeconds(15);
        AgentResolution? resolution = null;
        while (!run.Process.HasExited && DateTime.UtcNow < deadline)
        {
            resolution = AgentDiscovery.Resolve(run.Process.Id.ToString(), directoryOverride: run.Directory);
            if (resolution.Status == AgentDiscoveryStatus.Unsupported) break;
            await Task.Delay(100, ct);
        }

        Assert.False(run.Process.HasExited, Diagnostics(run, "不兼容 Core 的目标在自动接入被拒绝后退出。"));
        Assert.Equal(AgentDiscoveryStatus.Unsupported, resolution?.Status);
        Assert.Contains(AgentDiscovery.ApplicationAgentConflictPrefix, resolution?.Error);
        Assert.DoesNotContain(AgentDiscovery.Enumerate(run.Directory), i => i.Pid == run.Process.Id);

        // 拒绝必须发生在替换/加载之前：应用自己的 Core 保持一份，且不加载随载荷分发的适配器。
        var entries = await SnapshotAsync(run, ct);
        SingleEntry(entries, "SharpSight.Agent.Core");
        Assert.DoesNotContain(entries, line => line.StartsWith("SharpSight.Agent.Wpf|", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("StartupHookReferencedWpf", "ShF03.WpfReferenced.exe")]
    [InlineData("StartupHookReferencedAvalonia", "ShF03.AvaloniaReferenced.exe")]
    public async Task ExplicitIpcFailure_IsReportedWithoutRestartOrFakeSuccess(string project, string exe)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var run = Start(project, exe, "explicit-fail");

        var deadline = DateTime.UtcNow.AddSeconds(15);
        AgentResolution? resolution = null;
        while (!run.Process.HasExited && DateTime.UtcNow < deadline)
        {
            resolution = AgentDiscovery.Resolve(run.Process.Id.ToString(), directoryOverride: run.Directory);
            if (resolution.Status == AgentDiscoveryStatus.InitializationFailed) break;
            await Task.Delay(100, ct);
        }

        Assert.False(run.Process.HasExited, Diagnostics(run, "目标在显式 IPC 失败后退出。"));
        Assert.Equal(AgentDiscoveryStatus.InitializationFailed, resolution?.Status);
        Assert.DoesNotContain(AgentDiscovery.Enumerate(run.Directory), i => i.Pid == run.Process.Id);
        Assert.Contains("default-pipe-occupied", ReadFixtureLog(run));
        Assert.Contains("explicit-init-requested", ReadFixtureLog(run));

        // 释放同名管道后再观察：若 Hook 重试已失败的显式任务，此时管道已空闲，必然出现 ready。
        await File.WriteAllTextAsync(Path.Combine(run.Directory, "release-pipe"), "1", ct);
        await Task.Delay(5000, ct);
        Assert.False(run.Process.HasExited, Diagnostics(run, "目标在显式 IPC 失败后退出。"));
        Assert.DoesNotContain(AgentDiscovery.Enumerate(run.Directory), i => i.Pid == run.Process.Id);
        Assert.Contains("default-pipe-released", ReadFixtureLog(run));

        // 只允许框架自身那一份失败证据；Hook 可以记录「已观察同一失败」，但不能再发起一次框架初始化。
        var frameworkFailures = ReadRecords(run)
            .Where(r => r.State == AgentInitializationState.InitializationFailed
                && r.Framework is "WPF" or "Avalonia")
            .ToList();
        Assert.True(frameworkFailures.Count == 1,
            Diagnostics(run, $"显式 IPC 失败后出现 {frameworkFailures.Count} 条框架初始化失败记录（疑似自动重试）："
                + string.Join("；", frameworkFailures.Select(r => $"{r.Framework}/{r.Stage}/{r.ErrorType}"))));
    }

    [Fact]
    public async Task SingleFileApplicationWithReadableManifest_ReusesInstalledFrameworkAgent()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Fixtures();
        var bundle = Path.Combine(root, "publish", "StartupHookReferencedWpf", "release_win-x64", "ShF03.WpfReferenced.exe");
        Assert.True(File.Exists(bundle), $"单文件夹具不存在：{bundle}（先运行 SH-F03 构建脚本）。");

        var manifest = SingleFileRuntimeConfig.TryReadDependencies(bundle);
        Assert.NotNull(manifest);
        Assert.Contains("SharpSight.Agent.Wpf", System.Text.Encoding.UTF8.GetString(manifest!));

        // 清单可读意味着宿主不能把「未知」当成注入依据；依赖存在也不等于显式初始化。
        var preflight = StartupAgentLaunch.Preflight(
            Path.Combine(AppContext.BaseDirectory, "agents", "SharpSight.Agent.StartupHook.dll"), bundle);
        Assert.True(preflight.CanInject, preflight.Message);
        Assert.Contains("SharpSight.Agent.Wpf", preflight.ApplicationDependencies);

        await using var run = StartAt(bundle, "passive", Path.Combine(root, "extracted"), preflight.ApplicationDependencies);
        var instance = await WaitReadyAsync(run, ct);
        await AgentClient.InvokeAsync<AgentFindResult>(instance, AgentProtocol.MethodFind,
            new AgentFindRequest(null, null, null, null, 5, 0, null, AllRoots: true), 8, ct);

        var entries = await SnapshotAsync(run, ct);
        AssertRealInstance(instance, entries, Wpf, adapterInApplicationContext: true);
    }

    private static string AdapterName(string framework)
        => framework == Wpf ? "SharpSight.Agent.Wpf" : "SharpSight.Agent.Avalonia";

    private sealed class TargetRun : IAsyncDisposable
    {
        public required Process Process { get; init; }
        public required string Directory { get; init; }
        public required StartupScope Scope { get; init; }
        public required Task<string> Stdout { get; init; }
        public required Task<string> Stderr { get; init; }

        public async ValueTask DisposeAsync()
        {
            try { if (!Process.HasExited) Process.Kill(entireProcessTree: true); }
            catch (Exception) { }
            try { await Process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (Exception) { }
            try { await Task.WhenAll(Stdout, Stderr); }
            catch (Exception) { }
            Scope.Dispose();
            Process.Dispose();
        }
    }

    private static TargetRun Start(string project, string exe, string mode)
    {
        var root = Fixtures();
        return StartAt(Path.Combine(root, "bin", project, "release", exe), mode);
    }

    private static TargetRun StartAt(string executable, string mode, string? bundleExtractBase = null,
        string? applicationDependencies = null)
    {
        Assert.True(File.Exists(executable), $"夹具不存在：{executable}（先运行 SH-F03 构建脚本）。");
        var hook = Path.Combine(AppContext.BaseDirectory, "agents", "SharpSight.Agent.StartupHook.dll");
        Assert.True(File.Exists(hook), $"宿主构建未包含 Startup Hook：{hook}");

        var directory = Path.Combine(Path.GetTempPath(), "shf03-qa-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment[AgentDiscovery.DirectoryEnvironmentVariable] = directory;
        psi.Environment["SHF03_QA_DIR"] = directory;
        psi.Environment["SHF03_MODE"] = mode;
        psi.Environment.Remove("DOTNET_STARTUP_HOOKS");
        if (!string.IsNullOrEmpty(applicationDependencies))
            psi.Environment[AgentDiscovery.ApplicationDependenciesEnvironmentVariable] = applicationDependencies;
        else
            psi.Environment.Remove(AgentDiscovery.ApplicationDependenciesEnvironmentVariable);
        if (bundleExtractBase is not null)
        {
            Directory.CreateDirectory(bundleExtractBase);
            psi.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = bundleExtractBase;
        }

        var scope = new StartupScope();
        scope.Configure(psi, hook);
        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动夹具：{executable}");
        var run = new TargetRun
        {
            Process = process,
            Directory = directory,
            Scope = scope,
            Stdout = process.StandardOutput.ReadToEndAsync(),
            Stderr = process.StandardError.ReadToEndAsync(),
        };
        try { run.Scope.Bind(process); }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            throw;
        }
        return run;
    }

    private static async Task<AgentInstance> WaitReadyAsync(TargetRun run, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(18);
        while (!run.Process.HasExited && DateTime.UtcNow < deadline)
        {
            var match = AgentDiscovery.Enumerate(run.Directory).SingleOrDefault(i => i.Pid == run.Process.Id);
            if (match is not null) return match;
            await Task.Delay(100, ct);
        }
        var resolution = AgentDiscovery.Resolve(run.Process.Id.ToString(), directoryOverride: run.Directory);
        Assert.Fail(Diagnostics(run,
            $"18s 内未出现可用的 Agent 实例。发现状态={resolution.Status}；"
            + $"诊断={resolution.Error}；加载快照={ReadSnapshotIfPresent(run)}"));
        throw new UnreachableException();
    }

    private static async Task<string[]> SnapshotAsync(TargetRun run, CancellationToken ct)
    {
        var path = Path.Combine(run.Directory, "loaded.txt");
        if (File.Exists(path)) File.Delete(path);
        await File.WriteAllTextAsync(Path.Combine(run.Directory, "snapshot"), "1", ct);
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (!run.Process.HasExited && DateTime.UtcNow < deadline && !File.Exists(path))
            await Task.Delay(50, ct);
        Assert.True(File.Exists(path), Diagnostics(run, "未在期限内拿到目标进程的加载上下文快照。"));
        return await File.ReadAllLinesAsync(path, ct);
    }

    private static string SingleEntry(string[] entries, string name)
    {
        var matches = entries.Where(line => line.StartsWith(name + "|", StringComparison.Ordinal)).ToList();
        Assert.True(matches.Count == 1,
            $"期望 {name} 只加载一份，实际 {matches.Count} 份：{string.Join("；", matches)}。全部 SharpSight 程序集：{string.Join("；", entries)}");
        return matches[0];
    }

    private static string ContextOf(string entry)
    {
        var parts = entry.Split('|', 4);
        return parts.Length > 2 ? parts[2] : "";
    }

    private static void AssertRealInstance(AgentInstance instance, string[] entries, string framework,
        bool adapterInApplicationContext)
    {
        var adapter = SingleEntry(entries, AdapterName(framework));
        Assert.Equal("Default", ContextOf(SingleEntry(entries, "SharpSight.Agent.Core")));
        if (adapterInApplicationContext) Assert.Equal("Default", ContextOf(adapter));

        // ready 记录里的版本必须来自真正加载的那份程序集与目标框架，而不是宿主伪造的常量。
        var adapterVersion = Version.Parse(adapter.Split('|', 4)[1]);
        Assert.Equal(adapterVersion.ToString(3), instance.AgentVersion);
        Assert.StartsWith(framework == Wpf ? "8." : "11.3", instance.FrameworkVersion);
    }

    private static IReadOnlyList<AgentInitializationRecord> ReadRecords(TargetRun run)
    {
        var directory = AgentInitializationDiagnostics.ResolveDirectory(run.Directory);
        if (!Directory.Exists(directory)) return [];
        var records = new List<AgentInitializationRecord>();
        foreach (var file in Directory.EnumerateFiles(directory, "*" + AgentInitializationDiagnostics.FileSuffix))
        {
            try { records.Add(AgentJson.Deserialize<AgentInitializationRecord>(File.ReadAllText(file))); }
            catch (Exception) { }
        }
        return records;
    }

    private static string ReadFixtureLog(TargetRun run)
    {
        var path = Path.Combine(run.Directory, "fixture.log");
        if (!File.Exists(path)) return "";
        try { return File.ReadAllText(path); } catch (IOException) { return ""; }
    }

    private static string ReadSnapshotIfPresent(TargetRun run)
    {
        var path = Path.Combine(run.Directory, "loaded.txt");
        return File.Exists(path) ? string.Join("；", File.ReadAllLines(path)) : "(无)";
    }

    private static string Diagnostics(TargetRun run, string reason)
    {
        var stderr = run.Stderr.IsCompletedSuccessfully ? run.Stderr.Result : "(进程仍在运行)";
        return $"{reason}{Environment.NewLine}"
            + $"pid={run.Process.Id} exited={run.Process.HasExited} dir={run.Directory}{Environment.NewLine}"
            + $"夹具日志：{Environment.NewLine}{ReadFixtureLog(run)}{Environment.NewLine}"
            + $"目标 stderr：{Environment.NewLine}{stderr}";
    }

    private static string Fixtures()
    {
        var root = Environment.GetEnvironmentVariable("SHARPSIGHT_TEST_SH_F03_FIXTURES");
        if (root is null) Assert.Skip("未提供 SH-F03 专用夹具目录 SHARPSIGHT_TEST_SH_F03_FIXTURES。");
        return root;
    }
}
