using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DotNetDebuggerMcp.Services;
using SharedTestSupport;
using SharpSight.Agent.Core;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// Phase 03 五版本×两接入路径真实验收（WPF net8/net10 + Avalonia 11.3.0/12.0.0/12.2.1）：
/// NuGet 轴消费实际打包的 SharpSight.Agent.*，Hook 轴向未引用 Agent 的应用注入 Startup Hook。
/// 每格从真实进程校验：夹具来源收据 → 已加载产物证据 → 四类视觉诊断 IPC →
/// 四类副作用计数（自定义 getter、延迟资源、布局、模板）零增量 → 主动触发证明计数器存活。
/// 探针由夹具侧 SHARPSIGHT_VISUAL_PROBES=1 挂载；缺夹具环境时 Skip（不计通过）。
/// 准备与运行：
///   pwsh -File tests/Fixtures/build-nuget-visual-fixtures.ps1 -ArtifactsPath &lt;nuget根&gt;
///   pwsh -File tests/Fixtures/generate-startup-hook-testdata.ps1 -ArtifactsPath &lt;hook根&gt;
///   SHARPSIGHT_NUGET_FIXTURES=&lt;nuget根&gt; SHARPSIGHT_TEST_STARTUP_FIXTURES=&lt;hook根&gt; \
///     dotnet test --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj -c Release -- \
///     --filter-class DotNetDebuggerMcp.Tests.UiVisualDiagnosticsMatrixTests
/// StartupHook 矩阵依赖 --artifacts-path 位于仓库内：RepositoryRoot 从测试进程路径向上查找
/// DotNetDebuggerMcp.slnx 定位仓库根，短路径（如 %TEMP% 下）会因找不到仓库根而五格全败。
/// </summary>
[Collection("UiTools")]
public sealed class UiVisualDiagnosticsMatrixTests
{
    private const string ProbeGate = "SHARPSIGHT_VISUAL_PROBES";
    private const string NuGetFixtureEnv = "SHARPSIGHT_NUGET_FIXTURES";
    private const string HookFixtureEnv = "SHARPSIGHT_TEST_STARTUP_FIXTURES";
    private const string DeferredKey = "visualDeferredProbe";

    private static readonly string[] VisualMethods =
    [
        AgentProtocol.MethodVisualLayout, AgentProtocol.MethodVisualProperty,
        AgentProtocol.MethodVisualAppearance, AgentProtocol.MethodVisualResource,
    ];

    // Hook 轴收据的指纹根清单：必须与 tests/Fixtures/generate-startup-hook-testdata.ps1 的 $SourceRoots 一致。
    private static readonly string[] HookSourceRoots =
    [
        "tests/Fixtures/WpfBindingSample",
        "tests/Fixtures/AvaloniaSample",
        "tests/Fixtures/StartupHookWpf",
        "tests/Fixtures/StartupHookAvalonia",
        "tests/Fixtures/VisualProbes",
        "src/SharpSight.Agent.Core",
        "src/SharpSight.Agent.StartupHook",
        "src/SharpSight.Agent.Wpf",
        "src/SharpSight.Agent.Avalonia",
    ];

    private enum AccessPath { NuGet, StartupHook }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    [InlineData("11.3.0")]
    [InlineData("12.0.0")]
    [InlineData("12.2.1")]
    public async Task 实际NuGet接入五版本保持视觉诊断被动且证据完整(string cell)
        => await RunMatrixAsync(AccessPath.NuGet, cell);

    [Theory]
    [InlineData("wpf8")]
    [InlineData("wpf10")]
    [InlineData("ava1130")]
    [InlineData("ava1200")]
    [InlineData("ava1221")]
    public async Task StartupHook接入五版本保持视觉诊断被动且证据完整(string cell)
        => await RunMatrixAsync(AccessPath.StartupHook, cell);

    private static async Task RunMatrixAsync(AccessPath accessPath, string cell)
    {
        var ct = TestContext.Current.CancellationToken;
        var isWpf = cell.StartsWith("net", StringComparison.Ordinal) || cell.StartsWith("wpf", StringComparison.Ordinal);
        var (artifactKey, exeRelative) = ResolveVariant(accessPath, cell, isWpf);
        var fixtureRoot = Environment.GetEnvironmentVariable(
            accessPath == AccessPath.NuGet ? NuGetFixtureEnv : HookFixtureEnv);
        if (fixtureRoot is null)
        {
            Assert.Skip(accessPath == AccessPath.NuGet
                ? $"未提供 NuGet 消费夹具目录 {NuGetFixtureEnv}。"
                : $"未提供 Startup Hook 夹具目录 {HookFixtureEnv}。");
        }

        var exe = accessPath == AccessPath.NuGet
            ? BindingFixtureProvenance.RequireVerifiedExe(fixtureRoot, artifactKey, exeRelative)
            : BindingFixtureProvenance.RequireVerifiedExe(fixtureRoot, artifactKey, exeRelative, HookSourceRoots);
        Assert.True(File.Exists(exe), $"夹具 exe 缺失：{exe}");

        using var fixture = await FixtureProcess.StartAsync(accessPath, exe, fixtureRoot, ct);
        var instance = fixture.Instance;

        foreach (var method in VisualMethods) Assert.Contains(method, instance.Capabilities);
        AssertFramework(instance, cell, isWpf);

        // 启动期布局先排空，再以连续稳定读数确认布局计数不再自发增长。
        await fixture.FlushLayoutAsync(ct);
        await fixture.WaitForLayoutSettleAsync(ct);

        var host = await fixture.FindNodeAsync("visualProbe", ct);
        var layout = await fixture.FindNodeAsync("layoutProbe", ct);
        var templateProbe = await fixture.FindNodeAsync("templateProbe", ct);
        var templateCount = await fixture.FindNodeAsync("templateCountProbe", ct);
        var propertyProbe = await fixture.FindNodeAsync("propertyProbe", ct);
        var styleProbe = await fixture.FindNodeAsync("styleProbe", ct);
        var evidence = await fixture.FindNodeAsync("agentEvidence", ct);
        var deferredEval = await fixture.FindNodeAsync("deferredEvalButton", ct);
        var templateOff = await fixture.FindNodeAsync("templateOffButton", ct);
        var templateOn = await fixture.FindNodeAsync("templateOnButton", ct);
        var layoutInvalidate = await fixture.FindNodeAsync("layoutInvalidateButton", ct);

        var hostRef = await fixture.ReferenceAsync(host, ct);
        var layoutRef = await fixture.ReferenceAsync(layout, ct);
        var templateRef = await fixture.ReferenceAsync(templateCount, ct);

        var baseline = await ReadCountersAsync(fixture, hostRef, layoutRef, templateRef, isWpf, ct);

        // ===== 真实 IPC：布局 / 属性来源 / 外观（样式·模板·主题）/ 资源声明 =====
        var layoutResult = await fixture.InvokeAsync<AgentVisualLayoutResult>(
            AgentProtocol.MethodVisualLayout, new AgentVisualLayoutRequest(host), ct);
        Assert.Equal(host, layoutResult.Target.NodeId);
        Assert.True(layoutResult.MeasureValid, "布局查询后目标应保持测量有效。");
        Assert.True(layoutResult.ArrangeValid, "布局查询后目标应保持排列有效。");
        Assert.True(layoutResult.ActualSize.Width > 0 && layoutResult.ActualSize.Height > 0, "目标应有实际尺寸。");
        Assert.True(layoutResult.Parent is { NodeId: > 0 }, "目标应有可报告的父级。");
        Assert.True(layoutResult.Root is { NodeId: > 0 }, "目标应有可报告的根。");
        if (!isWpf) Assert.Equal(137, layoutResult.Width);

        var text = await fixture.InvokeAsync<AgentVisualPropertyResult>(
            AgentProtocol.MethodVisualProperty, new AgentVisualPropertyRequest(propertyProbe, "Text"), ct);
        Assert.Equal(isWpf ? "Local" : "LocalValue", text.Priority);
        Assert.Equal(isWpf ? "NotObserved" : "Unknown", text.BindingPresence);
        if (isWpf) Assert.Equal(AgentDiagnosticLabels.Unknown, text.Effective.Kind);
        else
        {
            Assert.Equal(AgentDiagnosticLabels.Scalar, text.Effective.Kind);
            Assert.Equal("local text", text.Effective.Value);
        }

        // 自定义属性（WPF 非 DP / Avalonia CLR 与 DirectProperty）必须按 Unsupported 拒绝且不执行 getter。
        await AssertUnsupportedAsync(fixture, host, "TrackedValue", ct);
        if (!isWpf) await AssertUnsupportedAsync(fixture, host, "TrackedDirect", ct);

        var style = await fixture.InvokeAsync<AgentVisualAppearanceResult>(
            AgentProtocol.MethodVisualAppearance, new AgentVisualAppearanceRequest(styleProbe, AgentAppearanceKind.Style), ct);
        Assert.NotNull(style.Style);
        if (!isWpf) Assert.Contains(style.Style!.Scan.Gaps, gap => gap.Contains("样式祖先", StringComparison.Ordinal));
        Assert.Contains(style.Style!.Rules,
            rule => rule.Scope == "Element" && rule.SetterProperties.Contains("Background", StringComparer.Ordinal));
        var filteredStyle = await fixture.InvokeAsync<AgentVisualAppearanceResult>(
            AgentProtocol.MethodVisualAppearance,
            new AgentVisualAppearanceRequest(styleProbe, AgentAppearanceKind.Style, "Background"), ct);
        Assert.NotEmpty(filteredStyle.Style!.Rules);
        Assert.All(filteredStyle.Style!.Rules,
            rule => Assert.Contains("Background", rule.SetterProperties, StringComparer.Ordinal));

        var template = await fixture.InvokeAsync<AgentVisualAppearanceResult>(
            AgentProtocol.MethodVisualAppearance, new AgentVisualAppearanceRequest(templateProbe, AgentAppearanceKind.Template), ct);
        Assert.NotNull(template.Template);
        Assert.NotEmpty(template.Template!.GeneratedNodes);
        Assert.True(template.Template.HasTemplate);
        var customTemplate = await fixture.InvokeAsync<AgentVisualAppearanceResult>(
            AgentProtocol.MethodVisualAppearance,
            new AgentVisualAppearanceRequest(templateCount, AgentAppearanceKind.Template), ct);
        Assert.NotNull(customTemplate.Template);

        var theme = await fixture.InvokeAsync<AgentVisualAppearanceResult>(
            AgentProtocol.MethodVisualAppearance, new AgentVisualAppearanceRequest(host, AgentAppearanceKind.Theme), ct);
        Assert.NotNull(theme.Theme);
        if (isWpf)
        {
            Assert.NotNull(theme.Theme!.SystemHighContrast);
            Assert.NotNull(theme.Theme.SystemThemeName);
            Assert.NotNull(theme.Theme.SystemThemeColor);
            var hasThemeMode = cell is "wpf10" || cell.StartsWith("net10", StringComparison.Ordinal);
            Assert.Equal(hasThemeMode ? "None" : null, theme.Theme.WindowThemeMode);
            Assert.Equal(hasThemeMode ? "None" : null, theme.Theme.ApplicationThemeMode);
        }
        else Assert.False(string.IsNullOrEmpty(theme.Theme!.ActualVariant), "主题查询应给出当前主题变体。");

        var resource = await fixture.InvokeAsync<AgentVisualResourceResult>(
            AgentProtocol.MethodVisualResource, new AgentVisualResourceRequest(host, DeferredKey), ct);
        Assert.Contains(resource.Declarations,
            declaration => declaration.Scope == "Element" && declaration.Owner is { NodeId: > 0 } && declaration.Owner.NodeId == host);
        var missing = await fixture.InvokeAsync<AgentVisualResourceResult>(
            AgentProtocol.MethodVisualResource, new AgentVisualResourceRequest(host, "visualDeferredProbeMissing"), ct);
        Assert.Empty(missing.Declarations);
        await AssertScanAndUnknownResultsAsync(fixture, host, isWpf, ct);
        if (!isWpf) await AssertAvaloniaSensitiveProbeAsync(fixture, ct);

        var malformed = await Assert.ThrowsAsync<AgentCallException>(() => fixture.InvokeAsync<AgentVisualLayoutResult>(
            AgentProtocol.MethodVisualLayout, new AgentVisualLayoutRequest(0), ct));
        Assert.Equal(AgentOutcome.Rejected, malformed.Outcome);

        // ===== 副作用边界：四类计数零增量 =====
        await fixture.FlushLayoutAsync(ct);
        var after = await ReadCountersAsync(fixture, hostRef, layoutRef, templateRef, isWpf, ct);
        Assert.Equal(baseline.Getter, after.Getter);
        Assert.Equal(baseline.Deferred, after.Deferred);
        Assert.Equal(baseline.Measure, after.Measure);
        Assert.Equal(baseline.Arrange, after.Arrange);
        Assert.Equal(baseline.Template, after.Template);
        if (!isWpf) Assert.Equal(baseline.DirectGetter, after.DirectGetter);
        await AssertDeferredStyleResourcesAsync(fixture, isWpf, ct);

        // ===== 计数器存活正控：主动触发必须可见，证明零增量不是死计数器 =====
        var getterBefore = await fixture.ReadCounterAsync(hostRef, "GetterReads", ct);
        var tracked = await fixture.ReadPathAsync(hostRef, "TrackedValue", ct);
        Assert.Equal("Read", tracked.State);
        Assert.True(await fixture.ReadCounterAsync(hostRef, "GetterReads", ct) > getterBefore,
            "自定义 getter 计数器必须对直接读取产生增量。");

        if (!isWpf)
        {
            var directBefore = await fixture.ReadCounterAsync(hostRef, "DirectGetterReads", ct);
            await fixture.ReadPathAsync(hostRef, "TrackedDirect", ct);
            Assert.True(await fixture.ReadCounterAsync(hostRef, "DirectGetterReads", ct) > directBefore,
                "DirectProperty getter 计数器必须对直接读取产生增量。");
        }

        var deferredBefore = await fixture.ReadCounterAsync(hostRef, "DeferredResourceEvals", ct);
        await fixture.InvokeActionAsync(deferredEval, ct);
        await fixture.WaitForCounterIncreaseAsync(hostRef, "DeferredResourceEvals", deferredBefore, ct);

        var templateBefore = await fixture.ReadCounterAsync(templateRef, "TemplateApplications", ct);
        await fixture.InvokeActionAsync(templateOff, ct);
        await fixture.FlushLayoutAsync(ct);
        await fixture.InvokeActionAsync(templateOn, ct);
        await fixture.FlushLayoutAsync(ct);
        Assert.True(await fixture.ReadCounterAsync(templateRef, "TemplateApplications", ct) > templateBefore,
            "模板计数器必须对卸下/恢复模板产生增量。");

        var measureBefore = await fixture.ReadCounterAsync(layoutRef, "MeasureCount", ct);
        await fixture.InvokeActionAsync(layoutInvalidate, ct);
        await fixture.FlushLayoutAsync(ct);
        Assert.True(await fixture.ReadCounterAsync(layoutRef, "MeasureCount", ct) > measureBefore,
            "布局计数器必须对真实布局失效产生增量。");

        // ===== 已加载产物证据 =====
        var refreshEvidence = await fixture.FindNodeAsync("refreshAgentEvidence", ct);
        var evidenceRequest = new AgentActionRequest(refreshEvidence, "raise-click", null, 0, null, null);
        var evidenceDispatch = await fixture.InvokeAsync<AgentActionResult>(AgentProtocol.MethodAction, evidenceRequest, ct);
        Assert.Equal(AgentOutcome.Dispatched, evidenceDispatch.Outcome);
        var loaded = ParseEvidence(await fixture.ReadValueAsync(evidence, ct));
        if (accessPath == AccessPath.NuGet)
            await AssertNuGetEvidenceAsync(fixtureRoot, exe, isWpf, loaded, ct);
        else
            AssertHookEvidence(exe, isWpf, loaded);
    }

    private static async Task AssertScanAndUnknownResultsAsync(FixtureProcess fixture, int host, bool isWpf, CancellationToken ct)
    {
        var partialProbe = await fixture.FindNodeAsync("partialResourceProbe", ct);
        const string key = "unscannedResourceKey";
        var partial = await fixture.InvokeAsync<JsonElement>(
            AgentProtocol.MethodVisualResource, new AgentVisualResourceRequest(partialProbe, key), ct);
        Assert.Empty(partial.GetProperty("declarations").EnumerateArray());
        Assert.True(partial.TryGetProperty("scan", out var partialScan), "跳过非标准字典时必须显式报告扫描缺口。");
        Assert.False(partialScan.GetProperty("isComplete").GetBoolean());
        Assert.Contains(partialScan.GetProperty("gaps").EnumerateArray(),
            gap => gap.GetString()!.Contains("ApplicationResourceDictionary", StringComparison.Ordinal));
        var complete = await fixture.InvokeAsync<JsonElement>(
            AgentProtocol.MethodVisualResource, new AgentVisualResourceRequest(host, key), ct);
        Assert.Empty(complete.GetProperty("declarations").EnumerateArray());
        Assert.True(complete.GetProperty("scan").GetProperty("isComplete").GetBoolean());
        var overBudgetNode = await fixture.FindNodeAsync("overBudgetResourceProbe", ct);
        var overBudget = await fixture.InvokeAsync<AgentVisualResourceResult>(
            AgentProtocol.MethodVisualResource, new AgentVisualResourceRequest(overBudgetNode, key), ct);
        Assert.Empty(overBudget.Declarations);
        Assert.False(overBudget.Scan.IsComplete);
        Assert.Contains(overBudget.Scan.Gaps, gap => gap.Contains("512", StringComparison.Ordinal));

        var noTemplate = await fixture.InvokeAsync<AgentVisualAppearanceResult>(AgentProtocol.MethodVisualAppearance,
            new AgentVisualAppearanceRequest(partialProbe, AgentAppearanceKind.Template), ct);
        Assert.False(noTemplate.Template!.HasTemplate);
        Assert.Empty(noTemplate.Template.GeneratedNodes);
        Assert.True(noTemplate.Template.Scan.IsComplete);

        var gridNode = await fixture.FindNodeAsync("gridLayoutProbe", ct);
        var gridLayout = await fixture.InvokeAsync<AgentVisualLayoutResult>(
            AgentProtocol.MethodVisualLayout, new AgentVisualLayoutRequest(gridNode), ct);
        Assert.Equal(0, gridLayout.ParentGrid!.Row);
        Assert.Equal(1, gridLayout.ParentGrid.RowSpan);
        Assert.True(gridLayout.WidthIsAuto);
        Assert.True(gridLayout.MaxWidthIsUnbounded);
        if (isWpf)
        {
            Assert.Equal([13d], gridLayout.ParentGrid.RowHeights);
            Assert.Empty(gridLayout.ParentGrid.ColumnWidths!);
            Assert.Equal("Stretch", gridLayout.HorizontalAlignment);
            Assert.Equal(new AgentVisualThickness(0, 0, 0, 0), gridLayout.Margin);
            Assert.Equal(new AgentVisualThickness(0, 0, 0, 0), gridLayout.Padding);
            var readOnly = await fixture.InvokeAsync<AgentVisualPropertyResult>(AgentProtocol.MethodVisualProperty,
                new AgentVisualPropertyRequest(host, "ActualWidth"), ct);
            Assert.Null(readOnly.Priority);
        }
        else
        {
            var bareNode = await fixture.FindNodeAsync("bareVisualProbe", ct);
            var bare = await fixture.InvokeAsync<JsonElement>(
                AgentProtocol.MethodVisualLayout, new AgentVisualLayoutRequest(bareNode), ct);
            foreach (var field in new[] { "measureValid", "arrangeValid", "desiredSize" })
                Assert.True(!bare.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null,
                    $"非 Layoutable 节点的 {field} 必须保持未知。");
            var defaultWidth = await fixture.InvokeAsync<AgentVisualPropertyResult>(AgentProtocol.MethodVisualProperty,
                new AgentVisualPropertyRequest(partialProbe, "Width"), ct);
            Assert.Equal("Default", defaultWidth.Priority);
            Assert.Null(gridLayout.ParentGrid.RowHeights);
            Assert.Null(gridLayout.ParentGrid.ColumnWidths);
            var skippedStyle = await fixture.InvokeAsync<AgentVisualAppearanceResult>(AgentProtocol.MethodVisualAppearance,
                new AgentVisualAppearanceRequest(partialProbe, AgentAppearanceKind.Style, "UnscannedSetter"), ct);
            Assert.Empty(skippedStyle.Style!.Rules);
            Assert.False(skippedStyle.Style.Scan.IsComplete);
            Assert.Contains(skippedStyle.Style.Scan.Gaps, gap => gap.Contains("ApplicationStyle", StringComparison.Ordinal));
        }
    }

    private static async Task AssertDeferredStyleResourcesAsync(FixtureProcess fixture, bool isWpf, CancellationToken ct)
    {
        var node = await fixture.FindNodeAsync("deferredStyleHost", ct);
        var reference = await fixture.ReferenceAsync(node, ct);
        var key = "visualDeferredStyleSetter";
        var countName = isWpf ? "DeferredValueCreated" : "FactoryBuilds";
        var before = await fixture.ReadCounterAsync(reference, countName, ct);
        Assert.Equal(0, before);

        var propertyName = isWpf ? "ToolTip" : "Text";
        var property = await fixture.InvokeAsync<AgentVisualPropertyResult>(AgentProtocol.MethodVisualProperty,
            new AgentVisualPropertyRequest(node, propertyName), ct);
        Assert.Equal("Default", property.Priority);
        var layout = await fixture.InvokeAsync<AgentVisualLayoutResult>(AgentProtocol.MethodVisualLayout,
            new AgentVisualLayoutRequest(node), ct);
        Assert.True(layout.MeasureValid is true && layout.ArrangeValid is true);
        var style = await fixture.InvokeAsync<AgentVisualAppearanceResult>(AgentProtocol.MethodVisualAppearance,
            new AgentVisualAppearanceRequest(node, AgentAppearanceKind.Style), ct);
        Assert.Contains(style.Style!.Rules, rule => rule.SetterProperties.Contains(propertyName, StringComparer.Ordinal)
            || rule.TriggerTypes.Contains("Trigger", StringComparer.Ordinal));
        var declarations = await fixture.InvokeAsync<AgentVisualResourceResult>(AgentProtocol.MethodVisualResource,
            new AgentVisualResourceRequest(node, key), ct);
        Assert.Empty(declarations.Declarations);
        Assert.True(declarations.Scan.IsComplete, "样式资源不在资源声明工具承诺的扫描范围内。");
        Assert.Contains(declarations.Limitations, limitation => limitation.Contains("样式", StringComparison.Ordinal));
        Assert.Equal(before, await fixture.ReadCounterAsync(reference, countName, ct));

        var activate = await fixture.FindNodeAsync("deferredStyleActivateButton", ct);
        await fixture.InvokeActionAsync(activate, ct);
        await fixture.FlushLayoutAsync(ct);
        await fixture.WaitForCounterIncreaseAsync(reference, countName, before, ct);
    }

    /// <summary>P1-01 独立断言（Avalonia）：framework Name/PasswordChar 不再控制属性隐藏；
    /// 派生 new 隐藏 Name/PasswordChar 经框架诊断路径不分发（正控按钮证明计数器存活）。</summary>
    private static async Task AssertAvaloniaSensitiveProbeAsync(FixtureProcess fixture, CancellationToken ct)
    {
        var probe = await fixture.FindNodeAsync("sensitiveNameProbe", ct);
        var width = await fixture.InvokeAsync<AgentVisualPropertyResult>(
            AgentProtocol.MethodVisualProperty, new AgentVisualPropertyRequest(probe, "Width"), ct);
        Assert.Equal(AgentDiagnosticLabels.Scalar, width.Effective.Kind);
        Assert.Equal("42", width.Effective.Value);
        // Name 在三版本均为 DirectProperty，诊断路径拒绝隐式调用 Getter。
        await AssertUnsupportedAsync(fixture, probe, "Name", ct);

        // 反证：隐藏计数控件经 ui_property_source 诊断路径不得增量。
        var nameHide = await fixture.FindNodeAsync("sensitiveNameHideProbe", ct);
        var nameHideRef = await fixture.ReferenceAsync(nameHide, ct);
        var pwdHide = await fixture.FindNodeAsync("sensitivePasswordProbe", ct);
        var pwdHideRef = await fixture.ReferenceAsync(pwdHide, ct);
        var pwdHide2 = await fixture.FindNodeAsync("sensitivePasswordHideProbe", ct);
        var pwdHide2Ref = await fixture.ReferenceAsync(pwdHide2, ct);
        var readButton = await fixture.FindNodeAsync("sensitiveHideReadButton", ct);
        var nameHideBefore = await fixture.ReadCounterAsync(nameHideRef, "HideReadCount", ct);
        var pwdHideBefore = await fixture.ReadCounterAsync(pwdHideRef, "HideReadCount", ct);
        var pwdHide2Before = await fixture.ReadCounterAsync(pwdHide2Ref, "HideReadCount", ct);

        await fixture.InvokeAsync<AgentVisualPropertyResult>(AgentProtocol.MethodVisualProperty,
            new AgentVisualPropertyRequest(nameHide, "Width"), ct);
        await fixture.InvokeAsync<AgentVisualPropertyResult>(AgentProtocol.MethodVisualProperty,
            new AgentVisualPropertyRequest(pwdHide, "Width"), ct);
        await fixture.InvokeAsync<AgentVisualPropertyResult>(AgentProtocol.MethodVisualProperty,
            new AgentVisualPropertyRequest(pwdHide2, "Width"), ct);
        await fixture.FlushLayoutAsync(ct);
        Assert.Equal(nameHideBefore, await fixture.ReadCounterAsync(nameHideRef, "HideReadCount", ct));
        Assert.Equal(pwdHideBefore, await fixture.ReadCounterAsync(pwdHideRef, "HideReadCount", ct));
        Assert.Equal(pwdHide2Before, await fixture.ReadCounterAsync(pwdHide2Ref, "HideReadCount", ct));

        // 正控：按钮经派生引用直读隐藏 getter，计数必须增量（证明零增量不是死计数器）。
        await fixture.InvokeActionAsync(readButton, ct);
        await fixture.WaitForCounterIncreaseAsync(nameHideRef, "HideReadCount", nameHideBefore, ct);
        await fixture.WaitForCounterIncreaseAsync(pwdHideRef, "HideReadCount", pwdHideBefore, ct);
        await fixture.WaitForCounterIncreaseAsync(pwdHide2Ref, "HideReadCount", pwdHide2Before, ct);
    }

    private static (string Key, string Exe) ResolveVariant(AccessPath accessPath, string cell, bool isWpf)
        => accessPath switch
        {
            AccessPath.NuGet when isWpf => ($"wpf/{cell}",
                $"wpf/{cell}/bin/WpfBindingDiagnosticSample/release_{cell}/WpfBindingDiagnosticSample.exe"),
            AccessPath.NuGet => ($"avalonia/{cell}",
                $"avalonia/{cell}/bin/AvaloniaBindingSample/release/AvaloniaBindingSample.exe"),
            _ when isWpf => (cell, $"{cell}/bin/StartupHookWpf/release/WpfBindingSample.exe"),
            _ => (cell, $"{cell}/bin/StartupHookAvalonia/release/AvaloniaSample.exe"),
        };

    private static void AssertFramework(AgentInstance instance, string cell, bool isWpf)
    {
        if (isWpf)
        {
            Assert.Equal("WPF", instance.Framework);
            var expected = cell.StartsWith("net8", StringComparison.Ordinal) || cell == "wpf8" ? 8 : 10;
            Assert.True(int.TryParse(instance.FrameworkVersion.Split('.')[0], out var declared) && declared == expected,
                $"发现记录的 WPF 主版本不符：{instance.FrameworkVersion}（期望 {expected}）。");
            return;
        }
        Assert.Equal("Avalonia", instance.Framework);
        var expectedPrefix = cell switch
        {
            "11.3.0" or "ava1130" => "11.3",
            "12.0.0" or "ava1200" => "12.0",
            _ => "12.2",
        };
        Assert.StartsWith(expectedPrefix, instance.FrameworkVersion, StringComparison.Ordinal);
    }

    private static async Task AssertUnsupportedAsync(FixtureProcess fixture, int node, string property, CancellationToken ct)
    {
        var error = await Assert.ThrowsAsync<AgentCallException>(() => fixture.InvokeAsync<AgentVisualPropertyResult>(
            AgentProtocol.MethodVisualProperty, new AgentVisualPropertyRequest(node, property), ct));
        Assert.Equal(AgentOutcome.Unsupported, error.Outcome);
    }

    private static async Task<(int Getter, int Deferred, int Measure, int Arrange, int Template, int DirectGetter)>
        ReadCountersAsync(FixtureProcess fixture, string hostRef, string layoutRef, string templateRef, bool isWpf, CancellationToken ct)
    {
        var getter = await fixture.ReadCounterAsync(hostRef, "GetterReads", ct);
        var deferred = await fixture.ReadCounterAsync(hostRef, "DeferredResourceEvals", ct);
        var measure = await fixture.ReadCounterAsync(layoutRef, "MeasureCount", ct);
        var arrange = await fixture.ReadCounterAsync(layoutRef, "ArrangeCount", ct);
        var template = await fixture.ReadCounterAsync(templateRef, "TemplateApplications", ct);
        var direct = isWpf ? 0 : await fixture.ReadCounterAsync(hostRef, "DirectGetterReads", ct);
        return (getter, deferred, measure, arrange, template, direct);
    }

    private static Dictionary<string, string> ParseEvidence(string text)
    {
        var loaded = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0) continue;
            loaded[part[..separator]] = part[(separator + 1)..];
        }
        return loaded;
    }

    private static async Task AssertNuGetEvidenceAsync(string fixtureRoot, string exe, bool isWpf,
        Dictionary<string, string> loaded, CancellationToken ct)
    {
        var exeDir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(exe)!) + Path.DirectorySeparatorChar;
        var agentNames = new[]
        {
            "SharpSight.Agent.Core", isWpf ? "SharpSight.Agent.Wpf" : "SharpSight.Agent.Avalonia",
        };
        Assert.DoesNotContain("SharpSight.Agent.StartupHook", loaded.Keys);

        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(fixtureRoot, BindingFixtureProvenance.ReceiptFileName), ct));
        Assert.Equal("nuget", receipt.RootElement.GetProperty("accessPath").GetString());

        var libraries = await ReadLibraries(exe, ct);
        foreach (var name in agentNames)
        {
            Assert.True(loaded.TryGetValue(name, out var location), $"已加载证据缺少 {name}：{string.Join(';', loaded.Keys)}");
            Assert.True(File.Exists(location), $"已加载程序集文件不存在：{location}");
            Assert.StartsWith(exeDir, Path.TrimEndingDirectorySeparator(location) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

            var package = receipt.RootElement.GetProperty("packages").GetProperty(name);
            var version = package.GetProperty("version").GetString()!;
            var entryName = name + "/" + version;
            Assert.True(libraries.TryGetProperty(entryName, out var library), $"deps.json 缺少包条目 {entryName}。");
            Assert.Equal("package", library.GetProperty("type").GetString());

            // 已加载 DLL 字节必须等于本地 feed nupkg 内容：证明消费的是本次打包产物。
            var nupkg = package.GetProperty("nupkg").GetString()!;
            var expected = package.GetProperty("sha256").GetString()!;
            Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(nupkg, ct))),
                StringComparer.OrdinalIgnoreCase);
            var loadedHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(location, ct)));
            var entryHashes = await HashZipEntriesAsync(nupkg, name + ".dll", ct);
            Assert.True(entryHashes.Any(hash => string.Equals(hash, loadedHash, StringComparison.OrdinalIgnoreCase)),
                $"已加载 {name} 与 nupkg 内容不一致。");
        }
    }

    private static void AssertHookEvidence(string exe, bool isWpf, Dictionary<string, string> loaded)
    {
        var exeDir = Path.GetDirectoryName(exe)!;
        var agentNames = new[]
        {
            "SharpSight.Agent.Core", isWpf ? "SharpSight.Agent.Wpf" : "SharpSight.Agent.Avalonia",
            "SharpSight.Agent.StartupHook",
        };
        foreach (var name in agentNames)
        {
            Assert.True(loaded.TryGetValue(name, out var location), $"已加载证据缺少 {name}：{string.Join(';', loaded.Keys)}");
            var agentsDir = name switch
            {
                "SharpSight.Agent.Core" => AppContext.BaseDirectory,
                "SharpSight.Agent.StartupHook" => Path.Combine(AppContext.BaseDirectory, "agents"),
                _ when isWpf => Path.Combine(AppContext.BaseDirectory, "agents", "wpf"),
                _ => Path.Combine(AppContext.BaseDirectory, "agents", "avalonia"),
            };
            agentsDir = Path.TrimEndingDirectorySeparator(agentsDir)
                + Path.DirectorySeparatorChar;
            Assert.True(location.StartsWith(agentsDir, StringComparison.OrdinalIgnoreCase),
                $"{name} 的已加载位置与宿主 Startup Hook 载荷布局不符：实际={location}，期望前缀={agentsDir}");
        }
        Assert.DoesNotContain(Directory.GetFiles(exeDir),
            file => Path.GetFileName(file).StartsWith("SharpSight.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(File.ReadAllText(Path.ChangeExtension(exe, ".deps.json")),
            "SharpSight.Agent", StringComparison.Ordinal);
    }

    private static async Task<JsonElement> ReadLibraries(string exe, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(exe, ".deps.json"), ct));
        return document.RootElement.GetProperty("libraries").Clone();
    }

    private static async Task<List<string>> HashZipEntriesAsync(string nupkg, string fileName, CancellationToken ct)
    {
        var hashes = new List<string>();
        using var archive = ZipFile.OpenRead(nupkg);
        foreach (var entry in archive.Entries)
        {
            if (!string.Equals(Path.GetFileName(entry.FullName), fileName, StringComparison.OrdinalIgnoreCase)) continue;
            await using var stream = entry.Open();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            hashes.Add(Convert.ToHexString(SHA256.HashData(buffer.ToArray())));
        }
        Assert.NotEmpty(hashes);
        return hashes;
    }

    /// <summary>夹具进程生命周期：启动（含接入配置与探针门控）、发现 Agent 实例、有界等待与销毁。</summary>
    private sealed class FixtureProcess(Process process, AgentInstance instance, string discoveryRoot, StartupScope? scope)
        : IDisposable
    {
        public AgentInstance Instance { get; } = instance;

        public static async Task<FixtureProcess> StartAsync(AccessPath accessPath, string exe, string fixtureRoot,
            CancellationToken ct)
        {
            var discovery = accessPath == AccessPath.StartupHook
                ? Path.Combine(fixtureRoot, "discovery", Guid.NewGuid().ToString("N"))
                : Path.Combine(Path.GetTempPath(), "phase03-matrix-" + Guid.NewGuid().ToString("N"));
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment[ProbeGate] = "1";

            StartupScope? scope = null;
            if (accessPath == AccessPath.StartupHook)
            {
                start.Environment[AgentDiscovery.DirectoryEnvironmentVariable] = discovery;
                var hook = Path.Combine(AppContext.BaseDirectory, "agents", "SharpSight.Agent.StartupHook.dll");
                Assert.True(File.Exists(hook), "宿主构建未包含 Startup Hook。");
                scope = new StartupScope();
                scope.Configure(start, hook);
            }

            var process = Process.Start(start)!;
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("FIXTURE-OUT: " + e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("FIXTURE-ERR: " + e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                scope?.Bind(process);
                AgentInstance? instance = null;
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (instance is null && !process.HasExited && DateTime.UtcNow < deadline)
                {
                    instance = AgentClient.Discover(accessPath == AccessPath.StartupHook ? discovery : null)
                        .SingleOrDefault(item => item.Pid == process.Id);
                    if (instance is null) await Task.Delay(100, ct);
                }
                Assert.True(instance is not null,
                    process.HasExited ? $"夹具进程提前退出（{process.ExitCode}）。" : "夹具未发布 Agent 实例。");
                return new FixtureProcess(process, instance!, discovery, scope);
            }
            catch
            {
                scope?.Dispose();
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.Dispose();
                throw;
            }
        }

        public Task<T> InvokeAsync<T>(string method, object request, CancellationToken ct)
            => AgentClient.InvokeAsync<T>(Instance, method, request, 8, ct);

        public async Task<int> FindNodeAsync(string automationId, CancellationToken ct)
        {
            var request = new AgentFindRequest(null, null, null, automationId, 20, 0, null, AgentTreeKind.Visual, AllRoots: true);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var result = await InvokeAsync<AgentFindResult>(AgentProtocol.MethodFind, request, ct);
                var match = result.Nodes.SingleOrDefault();
                if (match is not null) return match.Id;
                await Task.Delay(100, ct);
            }
            throw new InvalidOperationException($"夹具未找到探针节点 {automationId}。");
        }

        public async Task<string> ReferenceAsync(int node, CancellationToken ct)
        {
            var inspect = await InvokeAsync<AgentObjectInspectResult>(AgentProtocol.MethodObjectInspect,
                new AgentObjectInspectRequest(NodeId: node), ct);
            Assert.Equal("Inspected", inspect.State);
            return Assert.IsType<string>(inspect.Self?.Reference);
        }

        public async Task<int> ReadCounterAsync(string reference, string path, CancellationToken ct)
        {
            var result = await ReadPathAsync(reference, path, ct);
            Assert.Equal("Read", result.State);
            var text = result.Value?.Value?.Value;
            Assert.True(int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value),
                $"计数 {path} 不是整数：{text ?? "<null>"}");
            return value;
        }

        public async Task WaitForCounterIncreaseAsync(string reference, string path, int previous, CancellationToken ct)
        {
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (await ReadCounterAsync(reference, path, ct) > previous) return;
                await Task.Delay(25, ct);
            }
            Assert.Fail($"计数器 {path} 在主动触发后 5 秒内未从 {previous} 增长。");
        }

        public async Task<AgentObjectReadResult> ReadPathAsync(string reference, string path, CancellationToken ct)
            => await InvokeAsync<AgentObjectReadResult>(AgentProtocol.MethodObjectRead,
                new AgentObjectReadRequest(reference, Path: path), ct);

        public async Task<string> ReadValueAsync(int node, CancellationToken ct)
            => (await InvokeAsync<AgentGetResult>(AgentProtocol.MethodGet, new AgentGetRequest(node, "value"), ct)).Value;

        public async Task InvokeActionAsync(int node, CancellationToken ct)
        {
            var result = await InvokeAsync<AgentActionResult>(AgentProtocol.MethodAction,
                new AgentActionRequest(node, "invoke", null, 0, null, null), ct);
            Assert.Equal(AgentOutcome.Dispatched, result.Outcome);
        }

        /// <summary>排空待处理布局：WPF 树枚举在根上 UpdateLayout，两框架再补等宽延时让自动布局跑完。</summary>
        public async Task FlushLayoutAsync(CancellationToken ct)
        {
            var request = new AgentFindRequest(null, null, null, "visualProbe", 5, 0, null, AgentTreeKind.Visual, AllRoots: true);
            await InvokeAsync<AgentFindResult>(AgentProtocol.MethodFind, request, ct);
            await Task.Delay(300, ct);
        }

        public async Task WaitForLayoutSettleAsync(CancellationToken ct)
        {
            var reference = await ReferenceAsync(
                await FindNodeAsync("layoutProbe", ct), ct);
            var stable = 0;
            var last = -1;
            for (var attempt = 0; attempt < 50 && stable < 3; attempt++)
            {
                var current = await ReadCounterAsync(reference, "MeasureCount", ct);
                if (current == last) stable++; else stable = 0;
                last = current;
                if (stable < 3) await Task.Delay(100, ct);
            }
            Assert.True(stable >= 3, "布局计数未收敛，夹具启动期布局未稳定。");
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            finally
            {
                process.Dispose();
                scope?.Dispose();
                if (Directory.Exists(discoveryRoot)) Directory.Delete(discoveryRoot, recursive: true);
            }
        }
    }
}
