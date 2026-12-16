using System.Diagnostics;
using System.Text.Json;
using DotNetDebuggerMcp.Services;
using DotNetDebuggerMcp.Tools.Debugger;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Startup Hook 注入预检与启动复用：Hook 程序集合同、目标 .NET 8+/官方 feature switch 判定、
/// 第三方 DOTNET_STARTUP_HOOKS 顺序，以及预检失败时普通启动/纯 CLR 调试不被拖垮。
/// </summary>
[Collection("AppServices")]
public sealed class StartupAgentLaunchTests
{
    private static string TestHookPath => typeof(StartupHook).Assembly.Location;

    [Fact]
    public void Preflight_ValidHookAndNet8_Supported()
    {
        using var app = TempRuntimeConfig("net8.0");

        var preflight = StartupAgentLaunch.Preflight(TestHookPath, app.DllPath);

        Assert.Equal(StartupAgentPreflightStatus.Supported, preflight.Status);
        Assert.True(preflight.CanInject);
        Assert.Contains("8", preflight.Message);
    }

    [Fact]
    public void Preflight_MissingHook_Unsupported()
    {
        using var app = TempRuntimeConfig("net8.0");
        var missing = Path.Combine(Path.GetTempPath(), "missing-hook-" + Guid.NewGuid().ToString("N") + ".dll");

        var preflight = StartupAgentLaunch.Preflight(missing, app.DllPath);

        Assert.Equal(StartupAgentPreflightStatus.Unsupported, preflight.Status);
        Assert.False(preflight.CanInject);
        Assert.Contains("不存在", preflight.Message);
    }

    [Fact]
    public void Preflight_CorruptHook_Unsupported()
    {
        using var app = TempRuntimeConfig("net8.0");
        var corrupt = Path.Combine(Path.GetTempPath(), "corrupt-hook-" + Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllText(corrupt, "not a PE assembly");
        try
        {
            var preflight = StartupAgentLaunch.Preflight(corrupt, app.DllPath);

            Assert.Equal(StartupAgentPreflightStatus.Unsupported, preflight.Status);
            Assert.Contains("不是有效", preflight.Message);
        }
        finally
        {
            try { File.Delete(corrupt); } catch { }
        }
    }

    [Fact]
    public void Preflight_AssemblyWithoutHookType_Unsupported()
    {
        using var app = TempRuntimeConfig("net8.0");
        var noHook = typeof(StartupAgentLaunch).Assembly.Location;

        var preflight = StartupAgentLaunch.Preflight(noHook, app.DllPath);

        Assert.Equal(StartupAgentPreflightStatus.Unsupported, preflight.Status);
        Assert.Contains("StartupHook", preflight.Message);
    }

    [Fact]
    public void Preflight_RuntimeBelowNet8_Unsupported()
    {
        using var app = TempRuntimeConfig("net7.0");

        var preflight = StartupAgentLaunch.Preflight(TestHookPath, app.DllPath);

        Assert.Equal(StartupAgentPreflightStatus.Unsupported, preflight.Status);
        Assert.Contains(".NET 8", preflight.Message);
    }

    [Fact]
    public void Preflight_MissingRuntimeConfig_UnknownAndDiagnosesSingleFile()
    {
        using var app = TempAppWithoutRuntimeConfig();

        var preflight = StartupAgentLaunch.Preflight(TestHookPath, app.DllPath);

        Assert.Equal(StartupAgentPreflightStatus.Unknown, preflight.Status);
        Assert.False(preflight.CanInject);
        Assert.Contains("无法确认", preflight.Message);
        Assert.Contains("单文件", preflight.Message);
    }

    [Fact]
    public void Preflight_EmbeddedRuntimeConfigWithoutReadableDependencies_DoesNotInject()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ddm-singlefile-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "App.exe");
        File.WriteAllText(exe, "dummy");
        var config = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["runtimeOptions"] = new Dictionary<string, object>
            {
                ["tfm"] = "net8.0",
                ["framework"] = new Dictionary<string, object> { ["name"] = "Microsoft.NETCore.App", ["version"] = "8.0.0" },
                ["configProperties"] = new Dictionary<string, object>
                {
                    ["System.StartupHookProvider.IsSupported"] = true,
                },
            },
        });
        var previous = StartupAgentLaunch.EmbeddedRuntimeConfigReader;
        try
        {
            StartupAgentLaunch.EmbeddedRuntimeConfigReader = _ => config;
            var preflight = StartupAgentLaunch.Preflight(TestHookPath, exe);
            Assert.Equal(StartupAgentPreflightStatus.Unknown, preflight.Status);
            Assert.Contains("无法核对单文件包的内嵌依赖", preflight.Message);
        }
        finally
        {
            StartupAgentLaunch.EmbeddedRuntimeConfigReader = previous;
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Preflight_NoSidecarSingleFile_EmbeddedSwitchFalse_Unsupported()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ddm-singlefile-false-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "App.exe");
        File.WriteAllText(exe, "dummy");
        var config = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["runtimeOptions"] = new Dictionary<string, object>
            {
                ["tfm"] = "net8.0",
                ["configProperties"] = new Dictionary<string, object>
                {
                    ["System.StartupHookProvider.IsSupported"] = false,
                },
            },
        });
        var previous = StartupAgentLaunch.EmbeddedRuntimeConfigReader;
        try
        {
            StartupAgentLaunch.EmbeddedRuntimeConfigReader = _ => config;
            var preflight = StartupAgentLaunch.Preflight(TestHookPath, exe);
            Assert.Equal(StartupAgentPreflightStatus.Unsupported, preflight.Status);
            Assert.Contains("内嵌 runtimeconfig", preflight.Message);
        }
        finally
        {
            StartupAgentLaunch.EmbeddedRuntimeConfigReader = previous;
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Preflight_NoSidecarSingleFile_ReaderUnavailable_UnknownNotAssumedSupported()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ddm-singlefile-null-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "App.exe");
        File.WriteAllText(exe, "dummy");
        var previous = StartupAgentLaunch.EmbeddedRuntimeConfigReader;
        try
        {
            StartupAgentLaunch.EmbeddedRuntimeConfigReader = _ => null;
            var preflight = StartupAgentLaunch.Preflight(TestHookPath, exe);
            Assert.Equal(StartupAgentPreflightStatus.Unknown, preflight.Status);
            Assert.False(preflight.CanInject);
        }
        finally
        {
            StartupAgentLaunch.EmbeddedRuntimeConfigReader = previous;
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Preflight_RealSingleFileFixture_ReadsEmbeddedRuntimeConfig()
    {
        var root = Environment.GetEnvironmentVariable("SHARPSIGHT_TEST_STARTUP_FIXTURES");
        if (root is null) Assert.Skip("未提供 Startup Hook 专用夹具目录。");
        var exe = Path.Combine(root, "single-file", "publish", "StartupHookWpf", "release_win-x64", "WpfBindingSample.exe");
        if (!File.Exists(exe)) Assert.Skip($"单文件夹具不存在：{exe}");

        var preflight = StartupAgentLaunch.Preflight(TestHookPath, exe);

        Assert.Equal(StartupAgentPreflightStatus.Supported, preflight.Status);
        Assert.Contains(".NET 8", preflight.Message);
    }

    [Fact]
    public void Preflight_RuntimeConfigDisablesOfficialSwitch_Unsupported()
    {
        using var app = TempRuntimeConfig("net8.0", startupHookSupport: false);

        var preflight = StartupAgentLaunch.Preflight(TestHookPath, app.DllPath);

        Assert.Equal(StartupAgentPreflightStatus.Unsupported, preflight.Status);
        Assert.Contains("System.StartupHookProvider.IsSupported", preflight.Message);
        Assert.Contains("禁用", preflight.Message);
    }

    [Fact]
    public void Preflight_DevRuntimeConfigTrue_OverridesRuntimeFalse()
    {
        using var app = TempRuntimeConfig("net8.0", startupHookSupport: false, devStartupHookSupport: true);

        var preflight = StartupAgentLaunch.Preflight(TestHookPath, app.DllPath);

        Assert.Equal(StartupAgentPreflightStatus.Supported, preflight.Status);
    }

    [Fact]
    public void Preflight_DevRuntimeConfigFalse_OverridesRuntimeTrue()
    {
        using var app = TempRuntimeConfig("net8.0", startupHookSupport: true, devStartupHookSupport: false);

        var preflight = StartupAgentLaunch.Preflight(TestHookPath, app.DllPath);

        Assert.Equal(StartupAgentPreflightStatus.Unsupported, preflight.Status);
        Assert.Contains("禁用", preflight.Message);
    }

    [Fact]
    public void Configure_PreservesThirdPartyStartupHooksOrder()
    {
        using var scope = new StartupScope();
        var psi = new ProcessStartInfo { UseShellExecute = false };
        var first = Path.Combine(Path.GetTempPath(), "third-one.dll");
        var second = Path.Combine(Path.GetTempPath(), "third-two.dll");
        var hook = StartupAgentLaunch.ResolveHookPath();
        psi.Environment["DOTNET_STARTUP_HOOKS"] = first + Path.PathSeparator + second;

        scope.Configure(psi, hook);

        Assert.Equal(first + Path.PathSeparator + second + Path.PathSeparator + hook,
            psi.Environment["DOTNET_STARTUP_HOOKS"]);
        Assert.StartsWith("SharpSight.Startup.", psi.Environment["SHARPSIGHT_STARTUP_SCOPE"]);
    }

    [Fact]
    public async Task UiLaunch_WhenPreflightFails_StillStartsApplicationWithDiagnostic()
    {
        using var target = CreateTempDebugTarget(startupHookSupport: false);

        var result = await UiLaunchTool.UiLaunch(
            commandLine: $"\"{target.ExePath}\" sleep 10",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("已启动应用", result);
        Assert.Contains("Agent 注入：未启用", result);
        Assert.Contains("NuGet", result);
        Assert.Contains("ui_instances", result);
        Kill(ExtractPid(result));
    }

    [Fact]
    public async Task DebugLaunch_AgentRequested_WhenPreflightFails_StillStartsPureDebug()
    {
        using var target = CreateTempDebugTarget(startupHookSupport: false);

        try
        {
            var result = await DebugSessionTool.DebugLaunch(
                commandLine: $"\"{target.ExePath}\" sleep 10",
                timeoutSeconds: 20,
                agent: true,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Contains("已启动", result);
            Assert.Contains("Agent 注入：未启用", result);
            Assert.Contains("NuGet", result);
            Assert.Contains("ui_instances", result);
        }
        finally
        {
            await DebugSessionService.Manager.TerminateAsync(0, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task LaunchApplication_TargetStdinIsEof_SoAppIsNotLeftWaitingOnHostInput()
    {
        var exe = Path.Combine(Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!, "DebugTarget.exe");
        Assert.True(File.Exists(exe));
        var marker = Path.Combine(Path.GetTempPath(), "ddm-stdin-eof-" + Guid.NewGuid().ToString("N") + ".txt");
        var pid = 0;
        try
        {
            var outcome = StartupAgentLaunch.LaunchApplication(
                $"\"{exe}\" stdin \"{marker}\"", "", "", StartupAgentLaunch.ResolveHookPath(),
                TestContext.Current.CancellationToken);
            pid = outcome.ProcessId;

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && !File.Exists(marker))
                await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(marker), "目标进程未在 stdin EOF 后继续执行（仍在等待宿主输入）。");
            Assert.Equal("", File.ReadAllText(marker));
        }
        finally
        {
            if (pid > 0) Kill(pid);
            try { File.Delete(marker); } catch { }
        }
    }

    private static int ExtractPid(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text, @"pid=(\d+)");
        Assert.True(match.Success, $"结果中没有 pid：{text}");
        return int.Parse(match.Groups[1].Value);
    }

    private static void Kill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (ArgumentException) { }
    }

    private sealed class TempApp : IDisposable
    {
        public TempApp(string directory, string dllPath) { Directory = directory; DllPath = dllPath; }
        public string Directory { get; }
        public string DllPath { get; }
        public void Dispose() { try { System.IO.Directory.Delete(Directory, recursive: true); } catch { } }
    }

    private sealed class TempDebugTarget : IDisposable
    {
        public TempDebugTarget(string directory, string exePath) { Directory = directory; ExePath = exePath; }
        public string Directory { get; }
        public string ExePath { get; }
        public void Dispose() { try { System.IO.Directory.Delete(Directory, recursive: true); } catch { } }
    }

    private static TempApp TempAppWithoutRuntimeConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ddm-no-runtimeconfig-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, "App.dll");
        File.WriteAllText(dll, "");
        return new TempApp(dir, dll);
    }

    private static TempApp TempRuntimeConfig(string tfm, bool? startupHookSupport = null, bool? devStartupHookSupport = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ddm-runtime-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, "App.dll");
        File.WriteAllText(dll, "");

        var root = new Dictionary<string, object>
        {
            ["runtimeOptions"] = new Dictionary<string, object>
            {
                ["tfm"] = tfm,
                ["framework"] = new Dictionary<string, object> { ["name"] = "Microsoft.NETCore.App", ["version"] = "8.0.0" },
                ["configProperties"] = ConfigProperties(startupHookSupport),
            },
        };
        File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.json"), JsonSerializer.Serialize(root));

        if (devStartupHookSupport is not null)
        {
            var devRoot = new Dictionary<string, object>
            {
                ["runtimeOptions"] = new Dictionary<string, object>
                {
                    ["configProperties"] = ConfigProperties(devStartupHookSupport),
                },
            };
            File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.dev.json"), JsonSerializer.Serialize(devRoot));
        }
        return new TempApp(dir, dll);
    }

    private static Dictionary<string, object> ConfigProperties(bool? startupHookSupport)
    {
        var properties = new Dictionary<string, object>
        {
            ["System.Reflection.Metadata.MetadataUpdater.IsSupported"] = false,
        };
        if (startupHookSupport is not null)
            properties["System.StartupHookProvider.IsSupported"] = startupHookSupport.Value;
        return properties;
    }

    private static TempDebugTarget CreateTempDebugTarget(bool startupHookSupport)
    {
        var sourceDir = Path.GetDirectoryName(TestDataPaths.TestSamplesDll)!;
        var dir = Path.Combine(Path.GetTempPath(), "ddm-debugtarget-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "DebugTarget.exe");
        File.Copy(Path.Combine(sourceDir, "DebugTarget.exe"), exe);
        File.Copy(Path.Combine(sourceDir, "DebugTarget.dll"), Path.Combine(dir, "DebugTarget.dll"));

        var config = new Dictionary<string, object>
        {
            ["runtimeOptions"] = new Dictionary<string, object>
            {
                ["tfm"] = "net10.0",
                ["framework"] = new Dictionary<string, object> { ["name"] = "Microsoft.NETCore.App", ["version"] = "10.0.0" },
                ["configProperties"] = new Dictionary<string, object>
                {
                    ["System.StartupHookProvider.IsSupported"] = startupHookSupport,
                    ["System.Reflection.Metadata.MetadataUpdater.IsSupported"] = false,
                },
            },
        };
        File.WriteAllText(Path.ChangeExtension(exe, ".runtimeconfig.json"), JsonSerializer.Serialize(config));
        return new TempDebugTarget(dir, exe);
    }
}
