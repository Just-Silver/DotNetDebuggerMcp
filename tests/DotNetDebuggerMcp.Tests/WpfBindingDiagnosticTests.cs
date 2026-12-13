using System.Diagnostics;
using System.Reflection;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 01 WPF 绑定/属性诊断真实夹具回归（net8.0-windows 与 net10.0-windows）。
/// 夹具源码：tests/Fixtures/WpfBindingDiagnosticSample；产物由
/// tests/Fixtures/build-binding-diagnostic-fixtures.ps1 输出到
/// &lt;SHARPSIGHT_BINDING_FIXTURES&gt;/wpf/&lt;tfm&gt;/bin/WpfBindingDiagnosticSample/release_&lt;tfm&gt;/。
/// 断言只覆盖框架公开证据：绑定声明、解析终点、优先级、验证、显式更新与有界观察。
/// </summary>
[Collection("UiTools")]
public sealed class WpfBindingDiagnosticTests
{
    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ReadsActualWpfBindingsAndNativePropertySources(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var editor = await fixture.Inspect("editor", "Text", readSource: true);
        Assert.Equal("Active", editor.Binding.Status);
        Assert.Equal("TwoWay", editor.Binding.Mode);
        Assert.Equal("Explicit", editor.Binding.Trigger);
        Assert.Equal("Name", editor.Binding.Source.ResolvedMember);
        Assert.Equal("Inherited", editor.Binding.Source.DataContextPriority);
        Assert.Equal("Alice", editor.Binding.Source.SourceValue.Value);
        Assert.Equal("Alice", editor.Value.Effective.Value);
        Assert.True(editor.Value.IsExpression);

        var bindings = new[]
        {
            ("nested", "nested name"), ("indexed", "row zero"), ("overridden", "local context"),
            ("explicit", "explicit source"), ("byName", "element value"), ("self", "self value"),
            ("ancestor", "ancestor value"), ("nullValue", "null value"), ("emptySource", "empty source"),
        };
        foreach (var (id, expected) in bindings)
            Assert.Equal(expected, (await fixture.Inspect(id, "Text", readSource: true)).Value.Effective.Value);
        Assert.Equal("row zero", (await fixture.Inspect("indexed", "Text", readSource: true)).Binding.Source.SourceValue.Value);
        Assert.Equal("OneTime", (await fixture.Inspect("snapshot", "Text")).Binding.Mode);
        var failure = await fixture.Inspect("fallback", "Text", readSource: true);
        Assert.Equal("PathError", failure.Binding.Status);
        Assert.Equal("fallback value", failure.Value.Effective.Value);
        Assert.Contains("Naem", failure.Binding.Source.ReadEvidence);

        Assert.Equal("Style", (await fixture.Inspect("styled", "Background")).Value.Priority);
        Assert.Equal("ParentTemplate", (await fixture.Inspect("templatePart", "Background")).Value.Priority);
        var animated = await fixture.Inspect("animated", "Opacity");
        Assert.True(animated.Value.IsAnimated);
        Assert.Equal("0.75", animated.Value.Effective.Value);
        Assert.Equal("0.2", animated.Value.Base.Value);
        var coerced = await fixture.Inspect("coerced", "Value");
        Assert.True(coerced.Value.IsCoerced);
        Assert.Equal("10", coerced.Value.Effective.Value);
        Assert.Equal("25", coerced.Value.Local.Value);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ExposesValidationAndUpdateEvidenceWithoutEquatingDispatchWithSuccess(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        await fixture.Input("editor", "blocked");
        var blocked = await fixture.Update("editor", "source");
        Assert.Equal(AgentOutcome.Dispatched, blocked.Outcome);
        Assert.Contains(blocked.After.Validation, issue => issue.Scope == "Property" && issue.Message == "blocked by rule");
        Assert.Equal("Alice", (await fixture.Inspect("mirror", "Text")).Value.Effective.Value);

        await fixture.Input("editor", "throw");
        var failedWrite = await fixture.Update("editor", "source");
        Assert.Equal(AgentOutcome.Dispatched, failedWrite.Outcome);
        Assert.Contains(failedWrite.After.Validation, issue => issue.Kind == "ExceptionValidationRule");
        Assert.Equal("Alice", (await fixture.Inspect("mirror", "Text")).Value.Effective.Value);

        await fixture.Input("editor", "notify");
        await fixture.Update("editor", "source");
        await fixture.WaitValidation("editor", issues => issues.Count(x => x.Kind == "NotifyDataErrorValidationRule") == 2);
        Assert.Equal("notify", (await fixture.Inspect("mirror", "Text")).Value.Effective.Value);
        await fixture.Input("editor", "Bob");
        await fixture.Update("editor", "source");
        await fixture.WaitValidation("editor", issues => issues.Count == 0);
        Assert.Equal("Bob", (await fixture.Inspect("mirror", "Text")).Value.Effective.Value);
        Assert.Equal("Alice", (await fixture.Inspect("snapshot", "Text")).Value.Effective.Value);

        await fixture.Input("converted", "converter-invalid");
        Assert.Contains((await fixture.Update("converted", "source")).After.Validation, issue => issue.Kind == "ConversionValidationRule");
        await fixture.Input("converted", "converter-throws");
        var thrown = await Assert.ThrowsAsync<AgentCallException>(() => fixture.Update("converted", "source"));
        Assert.Equal(AgentOutcome.Failed, thrown.Outcome);
        // 更新失败沿用应用异常统一口径：带类型与框架消息，不再把业务异常消息吞掉。
        Assert.Contains(nameof(InvalidOperationException), thrown.Message, StringComparison.Ordinal);
        Assert.Contains("converter failed", thrown.Message, StringComparison.Ordinal);
        Assert.Equal("Bob", (await fixture.Inspect("mirror", "Text")).Value.Effective.Value);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task PropertyWatchEndsWhenItsControlIsRemoved(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var editor = await fixture.Find("editor");
        var remove = await fixture.Find("remove");
        var watch = fixture.Invoke<AgentPropertyWatchResult>(AgentProtocol.MethodPropertyWatch, new AgentPropertyWatchRequest(editor, "Text", 4000));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await fixture.Input("editor", "changed in place");
        Assert.Equal("changed in place", (await fixture.Inspect("editor", "Text")).Value.Effective.Value);
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(remove, "invoke", null, 0, null, null));
        var result = await watch;
        Assert.Equal("Detached", result.StopReason);
        Assert.Equal("Removed", result.Cleanup);
        Assert.Contains(result.Changes, change => change.OldValue.Value == "Alice" && change.NewValue.Value == "changed in place");
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task Watch_KeepsRawValuesWhenRenamedMidWatch(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var target = await fixture.Find("dynamicNameBox");
        var rename = await fixture.Find("renameButton");
        var watch = fixture.Invoke<AgentPropertyWatchResult>(AgentProtocol.MethodPropertyWatch,
            new AgentPropertyWatchRequest(target, "Text", 4000));
        await Task.Delay(300, TestContext.Current.CancellationToken);

        // 观察期把 Name 改为 Former敏感值：新值仍按原值记录。
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(rename, "invoke", null, 0, null, null));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await fixture.Input("dynamicNameBox", "renamed-value");

        var result = await watch;
        Assert.Equal("Elapsed", result.StopReason);
        Assert.Equal("Scalar", result.Initial.Kind);
        Assert.True(result.Total >= 1, $"Total={result.Total}，改名后的写入应被记录。");
        var change = result.Changes[0];
        Assert.Equal("Scalar", change.OldValue.Kind);
        Assert.Equal("Alice", change.OldValue.Value);
        Assert.Equal("Scalar", change.NewValue.Kind);
        Assert.Equal("renamed-value", change.NewValue.Value);
        Assert.Equal("Scalar", result.Current.Kind);
        Assert.Equal("renamed-value", result.Current.Value);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task FormerSensitiveGettersAreReadableAndThrowingGettersStayOutOfOutput(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var readsBefore = await fixture.ReadValue("passwordReads");
        var password = await fixture.Inspect("passwordBox", "Text", readSource: true);
        Assert.Equal("Scalar", password.Binding.Source.SourceValue.Kind);
        Assert.Equal("s3cret-value-must-not-leak", password.Binding.Source.SourceValue.Value);
        Assert.Equal("Password", password.Binding.Source.ResolvedMember);
        Assert.NotEqual(readsBefore, await fixture.ReadValue("passwordReads"));

        var boom = await fixture.Inspect("boomText", "Text", readSource: true);
        Assert.Contains("GetterFailed", boom.Binding.Source.ReadEvidence);
        Assert.DoesNotContain("inner-secret-message", boom.Binding.Source.ReadEvidence);
        Assert.NotEqual("inner-secret-message", boom.Binding.Source.SourceValue.Value);

        // 复合绑定：输出完整组合文本。
        var multi = await fixture.Inspect("multiSensitive", "Text", readSource: true);
        Assert.Equal("Scalar", multi.Value.Effective.Kind);
        Assert.Equal("Alice|s3cret-value-must-not-leak", multi.Value.Effective.Value);

        var middle = await fixture.Inspect("middleSensitive", "Text", readSource: true);
        Assert.Equal("Scalar", middle.Value.Effective.Kind);
        Assert.Equal("key-1", middle.Value.Effective.Value);
        Assert.Equal("Scalar", middle.Binding.Source.SourceValue.Kind);
        Assert.Equal("key-1", middle.Binding.Source.SourceValue.Value);
        Assert.Equal("Section.Token.Key", middle.Binding.Path);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ControlScopeValidationKeepsOnlyEvidenceNotText(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var dual = await fixture.Inspect("dualBox", "Text");
        Assert.Contains(dual.Validation, issue => issue.Scope == "Control" && issue.Kind == "ExceptionValidationRule" && issue.Message is null);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task ReportsColorPriorityAndDataContextProbeAsIndependentEvidence(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var color = await fixture.Inspect("colorProbe", "Background");
        Assert.True(color.Value.IsAnimated);
        Assert.Contains("FF0000", color.Value.Effective.Value);
        Assert.Contains("0000FF", color.Value.Local.Value);

        var probe = await fixture.Inspect("editor", "Text", dataContextPath: "Profile.Name");
        Assert.NotNull(probe.DataContextProbe);
        Assert.Equal("Read", probe.DataContextProbe!.State);
        Assert.Equal("nested name", probe.DataContextProbe.Value.Value);

        // 空来源无法区分「未设」与「显式 null」，不得据此归因为继承上下文。
        Assert.Equal("Unknown", (await fixture.Inspect("emptySource", "Text")).Binding.Source.Kind);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task UpdateTargetRefreshesAfterSilentSourceChange(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction,
            new AgentActionRequest(await fixture.Find("silentName"), "invoke", null, 0, null, null));
        Assert.Equal("Alice", (await fixture.Inspect("editor", "Text")).Value.Effective.Value);
        var updated = await fixture.Update("editor", "target");
        Assert.Equal("silent-set", updated.After.Value.Effective.Value);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task PropertyWatchEndsWhenItsWindowCloses(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction,
            new AgentActionRequest(await fixture.Find("openChild"), "invoke", null, 0, null, null));
        var childBox = await fixture.Find("childBox", allRoots: true);
        var closeChild = await fixture.Find("closeChild", allRoots: true);
        var watch = fixture.Invoke<AgentPropertyWatchResult>(AgentProtocol.MethodPropertyWatch, new AgentPropertyWatchRequest(childBox, "Text", 4000));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(closeChild, "invoke", null, 0, null, null));
        var result = await watch;
        Assert.Equal("Detached", result.StopReason);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task Update_RejectsStaleNodes_AndAcceptsAttachedMultiWindowAndPopup(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var editor = await fixture.Find("editor");
        var remove = await fixture.Find("remove");
        var openChild = await fixture.Find("openChild");
        var openPopup = await fixture.Find("openPopup");

        // 已移除的旧节点：更新必须拒绝，不得对失效目标执行更新。
        var removeResult = await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(remove, "invoke", null, 0, null, null));
        Assert.Equal(AgentOutcome.Dispatched, removeResult.Outcome);
        // 先等树枚举确认节点消失（独立于观察/更新产品保护的可观察脱树信号），再做拒绝断言。
        await fixture.WaitUntilAbsent("editor");
        var watchReject = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentPropertyWatchResult>(AgentProtocol.MethodPropertyWatch,
                new AgentPropertyWatchRequest(editor, "Text", 500)));
        Assert.Equal(AgentOutcome.Rejected, watchReject.Outcome);
        var detached = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentBindingUpdateResult>(AgentProtocol.MethodBindingUpdate,
                new AgentBindingUpdateRequest(editor, "Text", "source")));
        Assert.Equal(AgentOutcome.Rejected, detached.Outcome);
        Assert.Contains("脱离", detached.Message, StringComparison.Ordinal);

        // 多窗口正常场景：子窗口内已附着节点的更新照常受理。
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(openChild, "invoke", null, 0, null, null));
        var childBox = await fixture.Find("childBox", allRoots: true);
        var closeChild = await fixture.Find("closeChild", allRoots: true);
        var multiWindow = await fixture.Invoke<AgentBindingUpdateResult>(AgentProtocol.MethodBindingUpdate,
            new AgentBindingUpdateRequest(childBox, "Text", "source"));
        Assert.Equal(AgentOutcome.Dispatched, multiWindow.Outcome);

        // 窗口关闭后旧节点失效：更新必须拒绝。
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(closeChild, "invoke", null, 0, null, null));
        await fixture.WaitUntilAbsent("childBox", allRoots: true);
        var closed = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentBindingUpdateResult>(AgentProtocol.MethodBindingUpdate,
                new AgentBindingUpdateRequest(childBox, "Text", "source")));
        Assert.Equal(AgentOutcome.Rejected, closed.Outcome);
        Assert.Contains("脱离", closed.Message, StringComparison.Ordinal);

        // Popup 正常场景：弹层打开时子内容已附着，更新照常受理。
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(openPopup, "invoke", null, 0, null, null));
        var popupBox = await fixture.Find("popupBox", allRoots: true);
        var popupUpdate = await fixture.Invoke<AgentBindingUpdateResult>(AgentProtocol.MethodBindingUpdate,
            new AgentBindingUpdateRequest(popupBox, "Text", "source"));
        Assert.Equal(AgentOutcome.Dispatched, popupUpdate.Outcome);

        // 关闭 Popup：子内容脱离独立 PresentationSource，更新同样必须拒绝。
        var closePopup = await fixture.Find("closePopup");
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(closePopup, "invoke", null, 0, null, null));
        await fixture.WaitUntilAbsent("popupBox", allRoots: true);
        var popupClosed = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentBindingUpdateResult>(AgentProtocol.MethodBindingUpdate,
                new AgentBindingUpdateRequest(popupBox, "Text", "source")));
        Assert.Equal(AgentOutcome.Rejected, popupClosed.Outcome);
        Assert.Contains("脱离", popupClosed.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task Watch_RecordsRawValuesAcrossMultiBindingCycle(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var target = await fixture.Find("switchBox");
        var cycle = await fixture.Find("cycleButton");
        var watch = fixture.Invoke<AgentPropertyWatchResult>(AgentProtocol.MethodPropertyWatch,
            new AgentPropertyWatchRequest(target, "Text", 5000));
        await Task.Delay(300, TestContext.Current.CancellationToken);

        // 轮换：敏感 Binding → 含敏感子绑定的 MultiBinding → 干净 MultiBinding。
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(cycle, "invoke", null, 0, null, null));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await fixture.Invoke<AgentActionResult>(AgentProtocol.MethodAction, new AgentActionRequest(cycle, "invoke", null, 0, null, null));
        var result = await watch;

        Assert.Equal("Elapsed", result.StopReason);
        Assert.Equal("Scalar", result.Initial.Kind);
        Assert.Equal("s3cret-value-must-not-leak", result.Initial.Value);
        Assert.True(result.Total >= 2, $"Total={result.Total}，两次轮换都应被记录。");
        Assert.Contains(result.Changes,
            change => change.NewValue.Value == "s3cret-value-must-not-leak|Alice");
        Assert.Contains(result.Changes,
            change => change.NewValue.Value == "Alice|watch-0");
        Assert.Equal("Scalar", result.Current.Kind);
        Assert.Equal("Alice|watch-0", result.Current.Value);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task MultiBindingIsInspectedButNotExplicitlyUpdated(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var multi = await fixture.Inspect("multiText", "Text");
        Assert.Equal("Expression", multi.Binding.Presence);
        Assert.Equal("MultiBindingExpression", multi.Binding.Description);
        var rejected = await Assert.ThrowsAsync<AgentCallException>(() => fixture.Update("multiText", "source"));
        Assert.Equal(AgentOutcome.Unsupported, rejected.Outcome);
    }

    private sealed class Fixture(Process process, AgentInstance instance) : IDisposable
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public static async Task<Fixture> StartAsync(string framework)
        {
            var root = Environment.GetEnvironmentVariable("SHARPSIGHT_BINDING_FIXTURES")
                ?? Path.Combine(TestDataPaths.RepositoryRoot, "tests", "TestData", "BindingDiagnostics");
            var exe = Path.Combine(root, "wpf", framework, "bin", "WpfBindingDiagnosticSample", $"release_{framework}",
                "WpfBindingDiagnosticSample.exe");
            Assert.True(File.Exists(exe), $"缺少真实夹具 {exe}，请运行 tests/Fixtures/build-binding-diagnostic-fixtures.ps1。");
            var process = Process.Start(new ProcessStartInfo(exe)
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            // 夹具进程崩溃栈回显到测试输出：健康夹具不写 stderr，出现 FIXTURE-ERR 即为诊断线索。
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("FIXTURE-OUT: " + e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("FIXTURE-ERR: " + e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                for (var i = 0; i < 100 && !process.HasExited; i++)
                {
                    var instance = AgentClient.Discover().SingleOrDefault(item => item.Pid == process.Id);
                    if (instance is not null)
                    {
                        // 断言抛出也必须经下方 catch 销毁夹具进程。
                        AssertRuntimeFramework(instance, framework);
                        return new Fixture(process, instance);
                    }
                    await Task.Delay(100, Token);
                }
                throw new InvalidOperationException($"WPF {framework} 夹具未发布 Agent 实例。");
            }
            catch { DisposeProcess(process); throw; }
        }

        /// <summary>
        /// 发现记录的 WPF 主版本必须与夹具 TFM 一致，且与该主版本 WindowsDesktop 共享框架内
        /// PresentationFramework（夹具 Window 实际加载的程序集）公布的版本一致。
        /// </summary>
        private static void AssertRuntimeFramework(AgentInstance instance, string framework)
        {
            Assert.Equal("WPF", instance.Framework);
            var declared = int.TryParse(instance.FrameworkVersion.Split('.')[0], out var declaredMajor) ? declaredMajor : 0;
            var expected = framework == "net8.0-windows" ? 8 : 10;
            Assert.True(declared is 8 or 10, $"发现记录的 WPF 主版本无效：{instance.FrameworkVersion}（要求 8 或 10）。");
            Assert.Equal(expected, declared);

            var coreDll = typeof(object).Assembly.Location;
            Assert.False(string.IsNullOrEmpty(coreDll), "无法定位测试运行时共享框架目录（Assembly.Location 为空）。");
            var shared = Directory.GetParent(Path.GetDirectoryName(coreDll)!)!.Parent!.FullName;
            var desktopRoot = Path.Combine(shared, "Microsoft.WindowsDesktop.App");
            var desktopDir = Directory.GetDirectories(desktopRoot)
                .FirstOrDefault(item => Path.GetFileName(item).StartsWith(declared + ".", StringComparison.Ordinal));
            Assert.True(desktopDir is not null, $"未找到 {declared}.x 的 Microsoft.WindowsDesktop.App 共享框架（{desktopRoot}）。");
            var wpfAssembly = Path.Combine(desktopDir!, "PresentationFramework.dll");
            var version = AssemblyName.GetAssemblyName(wpfAssembly).Version;
            Assert.Equal(declared, version?.Major);
        }

        public Task<T> Invoke<T>(string method, object request) => AgentClient.InvokeAsync<T>(instance, method, request, 8, Token);

        public async Task<int> Find(string id, bool allRoots = false)
        {
            var request = new AgentFindRequest(null, null, null, id, 20, 20, null, AgentTreeKind.Visual, allRoots);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var result = await Invoke<AgentFindResult>(AgentProtocol.MethodFind, request);
                var match = result.Nodes.SingleOrDefault(node => node.AutomationId == id);
                if (match is not null) return match.Id;
                await Task.Delay(100, Token);
            }
            throw new InvalidOperationException($"WPF 夹具未找到 {id}。");
        }

        /// <summary>有界等待节点从树枚举中消失（独立于观察/更新产品保护的可观察脱树信号）。</summary>
        public async Task WaitUntilAbsent(string id, bool allRoots = false, int seconds = 5)
        {
            var request = new AgentFindRequest(null, null, null, id, 20, 20, null, AgentTreeKind.Visual, allRoots);
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                var result = await Invoke<AgentFindResult>(AgentProtocol.MethodFind, request);
                if (result.Total == 0) return;
                await Task.Delay(100, Token);
            }
            Assert.Fail($"WPF 夹具节点 {id} 在 {seconds}s 内未从树中消失。");
        }

        public async Task<AgentBindingDiagnosticResult> Inspect(
            string id, string property, bool readSource = false, string? dataContextPath = null)
            => await Invoke<AgentBindingDiagnosticResult>(AgentProtocol.MethodBindingInspect,
                new AgentBindingRequest(await Find(id), property, readSource, dataContextPath));

        public async Task<AgentBindingUpdateResult> Update(string id, string direction)
            => await Invoke<AgentBindingUpdateResult>(AgentProtocol.MethodBindingUpdate, new AgentBindingUpdateRequest(await Find(id), "Text", direction));

        public async Task Input(string id, string value)
            => await Invoke<AgentInputResult>(AgentProtocol.MethodInput, new AgentInputRequest(await Find(id), value, false));

        public async Task<string> ReadValue(string id)
            => (await Invoke<AgentGetResult>(AgentProtocol.MethodGet, new AgentGetRequest(await Find(id), "value"))).Value;

        public async Task WaitValidation(string id, Func<IReadOnlyList<AgentValidationIssue>, bool> matches)
        {
            var node = await Find(id);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var result = await Invoke<AgentBindingDiagnosticResult>(AgentProtocol.MethodBindingInspect, new AgentBindingRequest(node, "Text"));
                if (matches(result.Validation)) return;
                await Task.Delay(100, Token);
            }
            Assert.Fail("WPF 验证错误未变更为期望状态。");
        }

        public void Dispose() => DisposeProcess(process);

        private static void DisposeProcess(Process process)
        {
            using (process)
            {
                try
                {
                    if (process.HasExited) return;
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (ObjectDisposedException) { }      // 已释放（断言失败的二次销毁）
                catch (InvalidOperationException) { }   // 已退出
            }
        }
    }
}
