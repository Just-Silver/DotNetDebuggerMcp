using System.Diagnostics;
using System.IO.Pipes;
using DotNetDebuggerMcp.Services;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

public sealed class StartupScopeTests
{
    [Fact]
    public async Task ScopeAuthorizesOnlyTheBoundProcess()
    {
        using var scope = new StartupScope();
        var startInfo = new ProcessStartInfo();
        scope.Configure(startInfo, StartupAgentLaunch.ResolveHookPath());
        var pipe = startInfo.Environment["SHARPSIGHT_STARTUP_SCOPE"]!;
        using var expected = Process.GetCurrentProcess();
        scope.Bind(expected);

        Assert.Equal(1, await ReadPermissionAsync(pipe));
    }

    [Fact]
    public async Task ScopeInheritedByAnotherProcessCannotAuthorizeThatProcess()
    {
        using var scope = new StartupScope();
        var startInfo = new ProcessStartInfo();
        scope.Configure(startInfo, StartupAgentLaunch.ResolveHookPath());
        var pipe = startInfo.Environment["SHARPSIGHT_STARTUP_SCOPE"]!;
        using var expected = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec")!, "/d /q")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        expected.BeginOutputReadLine();
        expected.BeginErrorReadLine();
        try
        {
            scope.Bind(expected);
            Assert.Equal(-1, await ReadPermissionAsync(pipe));
            Assert.False(expected.HasExited);
        }
        finally
        {
            if (!expected.HasExited) expected.Kill();
            await expected.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task HookWithoutGrant_ReportsAuthorizationFailureWithoutAgentOrSecret()
    {
        var directory = Directory.CreateTempSubdirectory("startup-denied-");
        try
        {
            using var scope = new StartupScope();
            using var owner = Process.GetCurrentProcess();
            var targetPath = Path.Combine(TestDataPaths.RepositoryRoot, "tests", "TestData", "DebugTarget.exe");
            var info = new ProcessStartInfo(targetPath, "sleep 3")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new System.Text.UTF8Encoding(false),
                StandardErrorEncoding = new System.Text.UTF8Encoding(false),
            };
            info.Environment[AgentDiscovery.DirectoryEnvironmentVariable] = directory.FullName;
            scope.Configure(info, StartupAgentLaunch.ResolveHookPath());
            scope.Bind(owner);
            using var target = Process.Start(info)!;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var stderr = target.StandardError.ReadToEndAsync(deadline.Token);
            var stdout = target.StandardOutput.ReadToEndAsync(deadline.Token);
            await target.WaitForExitAsync(deadline.Token);
            await stdout;

            Assert.Equal(0, target.ExitCode);
            var message = await stderr;
            Assert.Contains("授权", message);
            Assert.Contains("未获确认", message);
            Assert.DoesNotContain(info.Environment[StartupScope.ScopeVariable]!, message);
            Assert.Empty(AgentDiscovery.Enumerate(directory.FullName));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<int> ReadPermissionAsync(string pipe)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await using var client = new NamedPipeClientStream(".", pipe, PipeDirection.In, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeout.Token);
        var value = new byte[1];
        try { return await client.ReadAsync(value, timeout.Token) == 0 ? -1 : value[0]; }
        catch (IOException) { return -1; }
    }
}
