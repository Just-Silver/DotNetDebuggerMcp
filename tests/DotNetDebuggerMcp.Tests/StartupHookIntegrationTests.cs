using System.Diagnostics;
using System.Security.Cryptography;
using DotNetDebugger.Engine.Models;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using DotNetDebuggerMcp.Tools.Screenshot;
using ModelContextProtocol.Protocol;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

[Collection("AppServices")]
public sealed class StartupHookIntegrationTests
{
    [Theory]
    [InlineData("wpf8", "StartupHookWpf", "WpfBindingSample", false)]
    [InlineData("wpf10", "StartupHookWpf", "WpfBindingSample", true)]
    [InlineData("ava1130", "StartupHookAvalonia", "AvaloniaSample", false)]
    [InlineData("ava1200", "StartupHookAvalonia", "AvaloniaSample", true)]
    [InlineData("ava1221", "StartupHookAvalonia", "AvaloniaSample", false)]
    [InlineData("self-contained", "StartupHookWpf", "WpfBindingSample", false, true)]
    [InlineData("single-file", "StartupHookWpf", "WpfBindingSample", false, true)]
    [InlineData("explicit", "WpfBindingSample", "WpfBindingSample", false)]
    [InlineData("explicit", "AvaloniaSample", "AvaloniaSample", false)]
    public async Task StartupHookConnectsToUnmodifiedApplication(string fixture, string project, string app, bool viaDotnet, bool published = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixtures = Fixtures();
        var hasExplicitAgent = fixture == "explicit";
        if (hasExplicitAgent)
        {
            var explicitDir = Environment.GetEnvironmentVariable("SHARPSIGHT_TEST_EXPLICIT_FIXTURES");
            if (explicitDir is null) Assert.Skip("未提供同时接入测试的显式夹具目录 SHARPSIGHT_TEST_EXPLICIT_FIXTURES。");
            fixtures = explicitDir;
        }
        var directory = hasExplicitAgent ? Path.Combine(fixtures, "bin", project, "release")
            : published ? Path.Combine(fixtures, fixture, "publish", project, "release_win-x64")
            : Path.Combine(fixtures, fixture, "bin", project, "release");
        var files = Directory.EnumerateFiles(directory).ToDictionary(path => path, Hash);
        if (!hasExplicitAgent)
            Assert.DoesNotContain(files.Keys, path => Path.GetFileName(path).StartsWith("SharpSight.", StringComparison.Ordinal));
        var deps = Path.Combine(directory, app + ".deps.json");
        if (hasExplicitAgent) Assert.Contains("SharpSight.Agent", File.ReadAllText(deps));
        else if (File.Exists(deps)) Assert.DoesNotContain("SharpSight.Agent", File.ReadAllText(deps));
        else Assert.Equal("single-file", fixture);

        var temp = Path.Combine(fixtures!, "discovery", Guid.NewGuid().ToString("N"));
        var hook = Path.Combine(AppContext.BaseDirectory, "agents", "SharpSight.Agent.StartupHook.dll");
        Assert.True(File.Exists(hook), "宿主构建未包含 Startup Hook。");
        var psi = new ProcessStartInfo(viaDotnet ? "dotnet" : Path.Combine(directory, app + ".exe"))
        {
            UseShellExecute = false,
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (viaDotnet) psi.ArgumentList.Add(Path.Combine(directory, app + ".dll"));
        psi.Environment[AgentDiscovery.DirectoryEnvironmentVariable] = temp;
        if (fixture == "single-file") psi.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(fixtures, "extracted");
        using var scope = new StartupScope();
        scope.Configure(psi, hook);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            scope.Bind(process);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            AgentInstance? instance = null;
            while (!process.HasExited && DateTime.UtcNow < deadline)
            {
                instance = AgentDiscovery.Enumerate(temp).SingleOrDefault(i => i.Pid == process.Id);
                if (instance is not null) break;
                await Task.Delay(100, ct);
            }

            Assert.True(instance is not null,
                process.HasExited ? $"目标退出 {process.ExitCode}: {await stderr}" : AgentDiscovery.Resolve(process.Id.ToString(), directoryOverride: temp).Error);
            foreach (var tree in new[] { AgentTreeKind.Visual, AgentTreeKind.Logical, AgentTreeKind.Semantic })
            {
                var nodes = await AgentClient.InvokeAsync<AgentFindResult>(instance!, AgentProtocol.MethodFind,
                    new AgentFindRequest(null, null, null, null, 200, 0, null, Tree: tree, AllRoots: true), 8, ct);
                Assert.NotEmpty(nodes.Nodes);
            }
            await ExerciseBusinessBehaviorAsync(instance!, ct);
            await ExerciseBindingErrorChannelAsync(instance!, ct);
            await ExerciseRuntimeObjectsAsync(instance!, ct);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
        }
        Assert.Equal(files.Keys.Order(StringComparer.Ordinal), Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal));
        foreach (var (path, hash) in files) Assert.Equal(hash, Hash(path));
    }

    private static async Task ExerciseBindingErrorChannelAsync(AgentInstance instance, CancellationToken ct)
    {
        Assert.Contains(AgentProtocol.MethodBindingErrors, instance.Capabilities);

        Task<AgentBindingErrorResult> Request(string action) => AgentClient.InvokeAsync<AgentBindingErrorResult>(
            instance, AgentProtocol.MethodBindingErrors, new AgentBindingErrorRequest(action), 8, ct);

        var before = await Request("query");
        Assert.Equal("Inactive", before.State.Status);
        Assert.Empty(before.Records);
        var started = await Request("start");
        Assert.Equal(instance.InstanceId, started.InstanceId);
        Assert.NotEqual("Inactive", started.State.Status);
        Assert.Equal(started.State.Channel, before.State.Channel);
        var stopped = await Request("stop");
        Assert.Equal("Inactive", stopped.State.Status);
    }

    private static async Task ExerciseRuntimeObjectsAsync(AgentInstance instance, CancellationToken ct)
    {
        Task<T> Request<T>(string method, object body) => AgentClient.InvokeAsync<T>(instance, method, body, 8, ct);
        async Task<int> Node(string id) => Assert.Single((await Request<AgentFindResult>(AgentProtocol.MethodFind,
            new AgentFindRequest(null, null, null, id, 10, 0, null, AllRoots: true))).Nodes).Id;

        var context = await Request<AgentDataContextResult>(AgentProtocol.MethodDataContext,
            new AgentDataContextRequest(await Node("nameBox")));
        if (instance.Framework == "WPF")
        {
            Assert.EndsWith(".ProbeViewModel", context.Context.Value.Type, StringComparison.Ordinal);
            var reference = Assert.IsType<string>(context.Context.Reference);
            var read = await Request<System.Text.Json.JsonElement>(AgentProtocol.MethodObjectRead,
                new AgentObjectReadRequest(reference, Path: "Name"));
            Assert.Contains("自动接入", System.Text.Json.JsonSerializer.Serialize(read, new System.Text.Json.JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("Null", context.Context.Value.Kind);
            Assert.Null(context.Context.Reference);
        }

        var readNode = await Node("commandRead");
        var inspection = await Request<AgentCommandInspectResult>(AgentProtocol.MethodCommandInspect,
            new AgentCommandInspectRequest(NodeId: await Node("commandButton"), PrepareExecution: true));
        Assert.Null(inspection.CanExecute);
        var ticket = Assert.IsType<string>(inspection.Ticket);
        var before = await Request<AgentGetResult>(AgentProtocol.MethodGet, new AgentGetRequest(readNode, "value"));
        Assert.Equal("命令:1", before.Value);
        var executed = await Request<AgentCommandExecutionResult>(AgentProtocol.MethodCommandExecute,
            new AgentCommandExecuteRequest(ticket));
        Assert.Equal("ExecuteReturned", executed.Stage);
        var after = await Request<AgentGetResult>(AgentProtocol.MethodGet, new AgentGetRequest(readNode, "value"));
        Assert.Equal("命令:2", after.Value);
    }

    [Theory]
    [InlineData("wpf8", "StartupHookWpf", "WpfBindingSample")]
    [InlineData("ava1200", "StartupHookAvalonia", "AvaloniaSample")]
    public async Task ClrLaunchDoesNotWaitForAgentAndContinueEnablesUi(string fixture, string project, string app)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixtures = Fixtures();
        var exe = Path.Combine(fixtures, fixture, "bin", project, "release", app + ".exe");
        var management = DebugSessionService.Manager;
        try
        {
            var result = await DebugSessionTool.DebugLaunch($"\"{exe}\"", agent: true, cancellationToken: ct);
            Assert.StartsWith("已启动并附加调试会话", result);
            var session = management.Active!;
            Assert.NotNull(session);
            var stopped = DateTime.UtcNow.AddSeconds(6);
            while (session.Buffer.CurrentState == DebugSessionState.None && DateTime.UtcNow < stopped)
                await Task.Delay(50, ct);
            Assert.Contains(session.Buffer.CurrentState, new[] { DebugSessionState.Attaching, DebugSessionState.Stopped });
            Assert.DoesNotContain(AgentDiscovery.Enumerate(), i => i.Pid == session.ProcessId);
            var beforeContinue = await UiTools.UiFind(process: session.ProcessId.ToString(), cancellationToken: ct);
            Assert.Contains("已被 CLR 调试器暂停", beforeContinue);
            Assert.Contains("NotExecuted", beforeContinue);
            await session.Session.ContinueAsync(ct);
            var instance = await WaitForAgentAsync(session.ProcessId, null, ct);
            Assert.NotNull(instance);
            await ExerciseBusinessBehaviorAsync(instance, ct);
        }
        finally { await management.TerminateAsync(ct: CancellationToken.None); }
    }

    [Fact]
    public async Task UnsupportedAvaloniaVersionDoesNotStartAgentOrStopApplication()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixtures = Fixtures();
        var exe = Path.Combine(fixtures, "ava1127", "bin", "StartupHookAvalonia", "release", "AvaloniaSample.exe");
        var discovery = Path.Combine(fixtures, "discovery", Guid.NewGuid().ToString("N"));
        var launch = StartupAgentLaunch.LaunchApplication($"\"{exe}\"", "", $"{AgentDiscovery.DirectoryEnvironmentVariable}={discovery}", "", ct);
        using var target = Process.GetProcessById(launch.ProcessId);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(12);
            AgentResolution? status = null;
            while (!target.HasExited && DateTime.UtcNow < deadline)
            {
                status = AgentDiscovery.Resolve(target.Id.ToString(), directoryOverride: discovery);
                if (status.Status == AgentDiscoveryStatus.Unsupported) break;
                await Task.Delay(100, ct);
            }
            Assert.False(target.HasExited);
            Assert.Equal(AgentDiscoveryStatus.Unsupported, status?.Status);
            Assert.Contains("avalonia-version-unsupported", status?.Error);
            Assert.Empty(AgentDiscovery.Enumerate(discovery));
        }
        finally
        {
            if (!target.HasExited) target.Kill(entireProcessTree: true);
            await target.WaitForExitAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SingleFileApplicationWithExplicitAgentRunsOnlyItsOwnAgent()
    {
        var ct = TestContext.Current.CancellationToken;
        var exe = Path.Combine(Fixtures(), "explicit-single-file", "publish", "AvaloniaSample", "release_win-x64", "AvaloniaSample.exe");
        var launch = StartupAgentLaunch.LaunchApplication($"\"{exe}\"", "", "", "", ct);
        using var target = Process.GetProcessById(launch.ProcessId);
        try
        {
            Assert.Contains("仅尝试复用", launch.InjectionText);
            var ready = await WaitForAgentAsync(launch.ProcessId, null, ct);
            Assert.NotNull(ready);
            await ExerciseBusinessBehaviorAsync(ready, ct);
            Assert.Single(AgentDiscovery.Enumerate(), i => i.Pid == target.Id);
        }
        finally
        {
            if (!target.HasExited) target.Kill(entireProcessTree: true);
            await target.WaitForExitAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ScreenshotUsesTheSamePngForInlineAndFileAfterAutomaticLaunch()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixtures = Fixtures();
        var exe = Path.Combine(fixtures, "wpf8", "bin", "StartupHookWpf", "release", "WpfBindingSample.exe");
        var launch = StartupAgentLaunch.LaunchApplication($"\"{exe}\"", "", "", "", ct);
        using var target = Process.GetProcessById(launch.ProcessId);
        try
        {
            var ready = await WaitForAgentAsync(launch.ProcessId, null, ct);
            Assert.NotNull(ready);
            var path = Path.Combine(fixtures, Guid.NewGuid().ToString("N") + ".png");
            var inline = await ScreenshotTool.Screenshot(mode: "element", element: "colorProbe", instance: ready.InstanceId, cancellationToken: ct);
            var file = await ScreenshotTool.Screenshot(mode: "element", element: "colorProbe", instance: ready.InstanceId, filePath: path, cancellationToken: ct);
            Assert.DoesNotContain(file.Content, content => content is ImageContentBlock);
            Assert.True(File.Exists(path), string.Join("\n", file.Content.OfType<TextContentBlock>().Select(block => block.Text)));
            var image = Assert.Single(inline.Content.OfType<ImageContentBlock>());
            Assert.Equal(image.DecodedData.ToArray(), await File.ReadAllBytesAsync(path, ct));
        }
        finally
        {
            if (!target.HasExited) target.Kill(entireProcessTree: true);
            await target.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static async Task<AgentInstance?> WaitForAgentAsync(int pid, string? directory, CancellationToken ct)
    {
        var end = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < end)
        {
            var agent = AgentDiscovery.Enumerate(directory).SingleOrDefault(i => i.Pid == pid);
            if (agent is not null) return agent;
            await Task.Delay(100, ct);
        }
        return null;
    }

    [Theory]
    [InlineData("ava1130")]
    [InlineData("ava1221")]
    public async Task DesktopWindowWithoutMainWindow_BecomesAvailableAfterDelayedCreation(string fixture)
    {
        var ct = TestContext.Current.CancellationToken;
        var fixtures = Fixtures();
        var executable = Path.Combine(fixtures, fixture, "bin", "StartupHookAvalonia", "release", "AvaloniaSample.exe");
        var discovery = Path.Combine(fixtures, "discovery", Guid.NewGuid().ToString("N"));
        var launch = StartupAgentLaunch.LaunchApplication($"\"{executable}\" --test-delayed-secondary-window", "",
            $"{AgentDiscovery.DirectoryEnvironmentVariable}={discovery}", "", ct);
        using var target = Process.GetProcessById(launch.ProcessId);
        try
        {
            var instance = await WaitForAgentAsync(target.Id, discovery, ct);
            Assert.True(instance is not null, AgentDiscovery.Resolve(target.Id.ToString(), directoryOverride: discovery).Error);
            var view = await AgentClient.InvokeAsync<AgentFindResult>(instance, AgentProtocol.MethodFind,
                new AgentFindRequest(null, null, null, "nameBox", 10, 0, null), 5, ct);
            Assert.Single(view.Nodes);
        }
        finally
        {
            if (!target.HasExited && !target.CloseMainWindow()) target.Kill(entireProcessTree: true);
            try { await target.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct); }
            finally { if (!target.HasExited) target.Kill(entireProcessTree: true); }
        }
    }

    [Fact]
    public async Task InheritedStartupHookDoesNotAuthorizeGuiChild()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixtures = Fixtures();
        var folder = Path.Combine(fixtures, "console", "bin", "StartupHookConsole", "release");
        var psi = new ProcessStartInfo(Path.Combine(folder, "StartupHookConsole.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("spawn");
        psi.ArgumentList.Add("dotnet");
        psi.ArgumentList.Add(Path.Combine(fixtures, "wpf8", "bin", "StartupHookWpf", "release", "WpfBindingSample.dll"));
        var discoveries = Path.Combine(fixtures, "discovery", Guid.NewGuid().ToString("N"));
        psi.Environment[AgentDiscovery.DirectoryEnvironmentVariable] = discoveries;
        Directory.CreateDirectory(discoveries);
        var thirdPartyLog = Path.Combine(discoveries, "third-party.log");
        var thirdParty = Path.Combine(fixtures, "third-party", "bin", "ThirdPartyStartupHook", "release", "ThirdPartyStartupHook.dll");
        psi.Environment["DOTNET_STARTUP_HOOKS"] = thirdParty;
        psi.Environment["SHARPSIGHT_TEST_THIRD_PARTY_LOG"] = thirdPartyLog;
        using var scope = new StartupScope();
        scope.Configure(psi, Path.Combine(AppContext.BaseDirectory, "agents", "SharpSight.Agent.StartupHook.dll"));
        using var parent = Process.Start(psi)!;
        var stderr = parent.StandardError.ReadToEndAsync(ct);
        try
        {
            // Bind after the child exists: neither process could have received approval or scrubbed the environment yet.
            using var reader = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reader.CancelAfter(TimeSpan.FromSeconds(8));
            Assert.Equal($"main pid={parent.Id}", await parent.StandardOutput.ReadLineAsync(reader.Token));
            var childLine = await parent.StandardOutput.ReadLineAsync(reader.Token);
            Assert.NotNull(childLine);
            Assert.StartsWith("child pid=", childLine);
            using var child = Process.GetProcessById(int.Parse(childLine["child pid=".Length..]));
            scope.Bind(parent);
            await Task.Delay(2000, ct);
            Assert.False(child.HasExited);
            var thirdPartyPids = await File.ReadAllLinesAsync(thirdPartyLog, ct);
            Assert.Equal(new[] { parent.Id.ToString(), child.Id.ToString() }, thirdPartyPids);
            Assert.DoesNotContain(AgentDiscovery.Enumerate(discoveries), record => record.Pid == child.Id || record.Pid == parent.Id);
        }
        finally
        {
            if (!parent.HasExited) await parent.StandardInput.WriteLineAsync();
            await parent.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
            await stderr;
        }
    }

    private static async Task ExerciseBusinessBehaviorAsync(AgentInstance instance, CancellationToken ct)
    {
        Task<T> Request<T>(string method, object body) => AgentClient.InvokeAsync<T>(instance, method, body, 8, ct);
        Task<AgentFindResult> Find(string? automationId = null) => Request<AgentFindResult>(AgentProtocol.MethodFind,
            new AgentFindRequest(null, null, null, automationId, 50, 0, null, AllRoots: true));
        async Task<int> Node(string id) => Assert.Single((await Find(id)).Nodes).Id;
        async Task Act(string id, string verb) => await Request<AgentActionResult>(AgentProtocol.MethodAction,
            new AgentActionRequest(await Node(id), verb, null, 0, null, null));
        async Task<string> Value(string id) => (await Request<AgentGetResult>(AgentProtocol.MethodGet,
            new AgentGetRequest(await Node(id), "value"))).Value;

        await Request<AgentInputResult>(AgentProtocol.MethodInput, new AgentInputRequest(await Node("nameBox"), "自动接入", true));
        Assert.Contains("自动接入", await Value("vmName"));
        await Act("submitButton", "invoke");
        Assert.Contains("自动接入", await Value("submitRead"));
        await Act("commandButton", "command");
        Assert.Equal("命令:1", await Value("commandRead"));
        await Act("counterButton", "raise-click");
        Assert.Equal("计数:1", await Value("counterRead"));

        foreach (var node in new int?[] { null, await Node("colorProbe") })
        {
            var screenshot = await Request<AgentScreenshotResult>(AgentProtocol.MethodScreenshot,
                new AgentScreenshotRequest(node, node is null, .5, AgentProtocol.MaxResponseBytes / 2));
            Assert.True(screenshot.PixelWidth > 0 && screenshot.PixelHeight > 0);
            var png = Convert.FromBase64String(screenshot.PngBase64);
            Assert.True(png.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }));
        }
        await Act("openPopupButton", "raise-click");
        Assert.NotEmpty((await Find("popupActionButton")).Nodes);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string Fixtures()
    {
        var fixtures = Environment.GetEnvironmentVariable("SHARPSIGHT_TEST_STARTUP_FIXTURES");
        if (fixtures is null) Assert.Skip("未提供 Startup Hook 专用夹具目录 SHARPSIGHT_TEST_STARTUP_FIXTURES。");
        return fixtures;
    }
}
