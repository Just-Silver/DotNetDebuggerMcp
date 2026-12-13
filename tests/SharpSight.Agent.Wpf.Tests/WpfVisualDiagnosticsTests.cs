using System.Diagnostics;
using System.Globalization;
using SharpSight.Agent.Core;
using SharedTestSupport;
using Xunit;

namespace SharpSight.Agent.Wpf.Tests;

/// <summary>
/// Phase03-R1 WPF 视觉诊断（布局/模板/主题）真实夹具回归（net8.0-windows 与 net10.0-windows）。
/// 夹具与 WpfRuntimeObjectTests 同源（WpfBindingDiagnosticSample），启动时置 SHARPSIGHT_VISUAL_PROBES=1
/// 挂载视觉探针。断言只经公开 IPC DTO，且只覆盖业务行为：可证实字段、扫描缺口、被动读取零副作用。
/// 夹具来源收据缺失/陈旧时启动即失败（BindingFixtureProvenance），不计静默通过。
/// </summary>
public sealed class WpfVisualDiagnosticsTests
{
    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 布局查询报告排列状态与元数据默认值且不强制布局(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var layout = await fixture.FindNode("layoutProbe");
        var reference = await fixture.Reference(layout.Id);
        var measureBefore = await fixture.ReadCounter(reference, "MeasureCount");
        var arrangeBefore = await fixture.ReadCounter(reference, "ArrangeCount");

        var result = await fixture.Invoke<AgentVisualLayoutResult>(AgentProtocol.MethodVisualLayout,
            new AgentVisualLayoutRequest(layout.Id));

        Assert.Equal(layout.Id, result.Target.NodeId);
        Assert.True(result.MeasureValid, "查询后目标应保持测量有效。");
        Assert.True(result.ArrangeValid, "查询后目标应保持排列有效。");
        Assert.Equal(100, result.DesiredSize!.Width);
        Assert.Equal(12, result.DesiredSize.Height);
        Assert.Equal(100, result.ActualSize.Width);
        Assert.Equal(12, result.ActualSize.Height);

        // 被动边界：显式设置的有效值（Width/Height=本地值）不读取，只报告可证实的元数据默认值。
        Assert.Null(result.Width);
        Assert.Null(result.Height);
        Assert.Null(result.WidthIsAuto);
        Assert.Equal(0, result.MinWidth);
        Assert.Equal(0, result.MinHeight);
        Assert.Null(result.MaxWidth);
        Assert.True(result.MaxWidthIsUnbounded, "未设置的 MaxWidth 应报告为无上限。");
        Assert.NotNull(result.Margin);
        Assert.Equal(0, result.Margin!.Left);
        Assert.Equal(0, result.Margin.Top);
        Assert.Equal("Stretch", result.HorizontalAlignment);
        Assert.Equal("Stretch", result.VerticalAlignment);
        Assert.Equal("Visible", result.Visibility);
        Assert.True(result.EffectiveVisibility);
        Assert.False(result.ClipToBounds);
        Assert.False(result.HasClip);
        Assert.False(result.HasTransform);

        Assert.NotNull(result.Parent);
        Assert.NotNull(result.Root);
        Assert.NotNull(result.ParentBounds);
        Assert.NotNull(result.ParentBoundsMeaning);
        Assert.NotNull(result.ParentLayoutSlot);
        Assert.Null(result.ParentGrid); // 直接父级为 StackPanel，Grid 轨道不适用。

        // 读取不强制布局。
        Assert.Equal(measureBefore, await fixture.ReadCounter(reference, "MeasureCount"));
        Assert.Equal(arrangeBefore, await fixture.ReadCounter(reference, "ArrangeCount"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 派生Grid轨道按声明顺序报告实际尺寸(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var child = await fixture.FindNode("derivedGridProbe");

        var result = await fixture.Invoke<AgentVisualLayoutResult>(AgentProtocol.MethodVisualLayout,
            new AgentVisualLayoutRequest(child.Id));

        var grid = result.ParentGrid;
        Assert.NotNull(grid);
        // 夹具派生轨道的隐藏 getter 返回 -101/-102 哨兵；精确相等同时证明未调用隐藏 getter。
        Assert.Equal([13d, 21d, 8d], grid!.RowHeights!);
        Assert.Equal([9d, 17d], grid.ColumnWidths!);
        Assert.False(grid.Truncated);
        Assert.Equal(0, grid.Row);
        Assert.Equal(0, grid.Column);
        Assert.DoesNotContain(result.Limitations, item => item.Contains("派生", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 未设置尺寸约束的元素报告Auto与无上限标记(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var button = await fixture.FindNode("templateProbe");

        var result = await fixture.Invoke<AgentVisualLayoutResult>(AgentProtocol.MethodVisualLayout,
            new AgentVisualLayoutRequest(button.Id));

        Assert.Null(result.Width);
        Assert.True(result.WidthIsAuto, "未设置 Width 的元素应报告 Auto。");
        Assert.True(result.HeightIsAuto, "未设置 Height 的元素应报告 Auto。");
        Assert.True(result.MaxWidthIsUnbounded);
        Assert.True(result.MaxHeightIsUnbounded);
        Assert.Equal(0, result.MinWidth);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 模板查询报告模板存在性生成节点与自定义类型扫描缺口(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var button = await fixture.FindNode("templateProbe");
        var custom = await fixture.FindNode("templateCountProbe");
        var customReference = await fixture.Reference(custom.Id);
        var applicationsBefore = await fixture.ReadCounter(customReference, "TemplateApplications");

        // 框架类型控件：模板存在、模板生成节点可枚举、扫描完整。
        var standard = await fixture.Appearance(button.Id, AgentAppearanceKind.Template);
        Assert.NotNull(standard.Template);
        Assert.True(standard.Template!.HasTemplate, "Button 应报告存在模板。");
        Assert.Contains("ControlTemplate", standard.Template.TemplateType ?? "", StringComparison.Ordinal);
        Assert.False(standard.Template.HasTemplatedParent);
        Assert.Null(standard.Template.TemplatedParent);
        Assert.NotEmpty(standard.Template.GeneratedNodes);
        Assert.True(standard.Template.Scan.IsComplete,
            $"框架控件模板扫描应完整，缺口：{string.Join("；", standard.Template.Scan.Gaps)}");

        // 应用派生控件：模板存在性可读，但子树可能执行应用重写，必须标记扫描缺口。
        var customResult = await fixture.Appearance(custom.Id, AgentAppearanceKind.Template);
        Assert.NotNull(customResult.Template);
        Assert.True(customResult.Template!.HasTemplate, "自定义控件应报告存在模板。");
        Assert.False(customResult.Template.Scan.IsComplete, "应用派生视觉类型的子树扫描必须标记缺口。");
        Assert.NotEmpty(customResult.Template.Scan.Gaps);
        Assert.Empty(customResult.Template.GeneratedNodes);

        // 外观查询不重新应用模板。
        Assert.Equal(applicationsBefore,
            await fixture.ReadCounter(customReference, "TemplateApplications"));
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 模板开关后模板存在性如实翻转且按名称筛选被拒绝(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var custom = await fixture.FindNode("templateCountProbe");

        await fixture.Action("templateOffButton", "invoke");
        await fixture.WaitForTemplate(custom.Id, expected: false);

        await fixture.Action("templateOnButton", "invoke");
        await fixture.WaitForTemplate(custom.Id, expected: true);

        // WPF 模板节点名称依赖属性可能求值延迟资源，按名称筛选不可用。
        var rejected = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Appearance(custom.Id, AgentAppearanceKind.Template, filter: "any"));
        Assert.Equal(AgentOutcome.Unsupported, rejected.Outcome);
    }

    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 主题查询报告系统主题缓存读数且变体字段保持未观察(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var host = await fixture.FindNode("visualProbe");

        var result = await fixture.Appearance(host.Id, AgentAppearanceKind.Theme);

        Assert.NotNull(result.Theme);
        Assert.NotNull(result.Theme!.SystemHighContrast);
        Assert.False(string.IsNullOrEmpty(result.Theme.SystemThemeName),
            "系统主题名应来自 SystemParameters 缓存读数。");
        Assert.NotNull(result.Theme.SystemThemeColor);

        // WPF 无请求主题变体概念：变体值与 Has* 观察标记都保持未观察。
        Assert.Null(result.Theme.ActualVariant);
        Assert.Null(result.Theme.RequestedVariant);
        Assert.Null(result.Theme.RootRequestedVariant);
        Assert.Null(result.Theme.ApplicationRequestedVariant);
        Assert.Null(result.Theme.HasActualVariant);
        Assert.Null(result.Theme.HasRequestedVariant);

        var expectedThemeMode = framework.StartsWith("net8", StringComparison.Ordinal) ? null : "None";
        Assert.Equal(expectedThemeMode, result.Theme.WindowThemeMode);
        Assert.Equal(expectedThemeMode, result.Theme.ApplicationThemeMode);
    }

    /// <summary>非 UIElement 内容元素（Run）不提供 WPF 布局状态，按 Unsupported 拒绝。</summary>
    [Theory]
    [InlineData("net8.0-windows")]
    [InlineData("net10.0-windows")]
    public async Task 非UIElement内容节点的布局查询按能力边界拒绝(string framework)
    {
        using var fixture = await Fixture.StartAsync(framework);
        var run = await fixture.FindByType("System.Windows.Documents.Run");

        var rejected = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.Invoke<AgentVisualLayoutResult>(AgentProtocol.MethodVisualLayout,
                new AgentVisualLayoutRequest(run.Id)));
        Assert.Equal(AgentOutcome.Unsupported, rejected.Outcome);
    }

    private sealed class Fixture(Process process, AgentInstance instance) : IDisposable
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public static async Task<Fixture> StartAsync(string framework)
        {
            var exe = BindingFixtureProvenance.RequireVerifiedExe(
                $"wpf/{framework}",
                $"wpf/{framework}/bin/WpfBindingDiagnosticSample/release_{framework}/WpfBindingDiagnosticSample.exe");
            var start = new ProcessStartInfo(exe)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // 视觉副作用探针（布局/模板计数）受该门控挂载；未设置时夹具保持既有布局。
            start.Environment["SHARPSIGHT_VISUAL_PROBES"] = "1";
            var process = Process.Start(start)!;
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
                        Assert.Equal("WPF", instance.Framework);
                        return new Fixture(process, instance);
                    }
                    await Task.Delay(100, Token);
                }
                throw new InvalidOperationException($"WPF {framework} 夹具未发布 Agent 实例。");
            }
            catch
            {
                DisposeProcess(process);
                throw;
            }
        }

        public Task<T> Invoke<T>(string method, object request, int timeoutSeconds = 8)
            => AgentClient.InvokeAsync<T>(Instance, method, request, timeoutSeconds, Token);

        private AgentInstance Instance { get; } = instance;

        public async Task<AgentNode> FindNode(string id, bool allRoots = false)
        {
            var request = new AgentFindRequest(null, null, null, id, 200, 30, null, AgentTreeKind.Visual, allRoots);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var result = await Invoke<AgentFindResult>(AgentProtocol.MethodFind, request);
                var match = result.Nodes.SingleOrDefault(node => node.AutomationId == id);
                if (match is not null) return match;
                await Task.Delay(100, Token);
            }
            throw new InvalidOperationException($"WPF 夹具未找到 {id}。");
        }

        public async Task<AgentNode> FindByType(string fullName)
        {
            var request = new AgentFindRequest(null, null, fullName, null, 200, 30, null,
                AgentTreeKind.Logical, AllRoots: true);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var result = await Invoke<AgentFindResult>(AgentProtocol.MethodFind, request);
                var match = result.Nodes.FirstOrDefault(node =>
                    string.Equals(node.FullType, fullName, StringComparison.Ordinal));
                if (match is not null) return match;
                await Task.Delay(100, Token);
            }
            throw new InvalidOperationException($"WPF 夹具未找到类型 {fullName}。");
        }

        public Task<AgentVisualAppearanceResult> Appearance(int nodeId, AgentAppearanceKind kind,
            string? filter = null)
            => Invoke<AgentVisualAppearanceResult>(AgentProtocol.MethodVisualAppearance,
                new AgentVisualAppearanceRequest(nodeId, kind, filter));

        public async Task WaitForTemplate(int nodeId, bool expected)
        {
            bool? observed = null;
            for (var attempt = 0; attempt < 30; attempt++)
            {
                observed = (await Appearance(nodeId, AgentAppearanceKind.Template)).Template!.HasTemplate;
                if (observed == expected) return;
                await Task.Delay(100, Token);
            }
            Assert.Equal(expected, observed);
        }

        public async Task<string> Reference(int nodeId)
        {
            var inspect = await Invoke<AgentObjectInspectResult>(AgentProtocol.MethodObjectInspect,
                new AgentObjectInspectRequest(NodeId: nodeId));
            Assert.Equal("Inspected", inspect.State);
            return Assert.IsType<string>(inspect.Self?.Reference);
        }

        public async Task<int> ReadCounter(string reference, string path)
        {
            var result = await Invoke<AgentObjectReadResult>(AgentProtocol.MethodObjectRead,
                new AgentObjectReadRequest(reference, Path: path));
            Assert.Equal("Read", result.State);
            var text = result.Value?.Value?.Value;
            Assert.True(int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value),
                $"计数 {path} 不是整数：{text ?? "<null>"}");
            return value;
        }

        public async Task Action(string id, string verb)
        {
            var node = await FindNode(id, allRoots: true);
            var result = await Invoke<AgentActionResult>(AgentProtocol.MethodAction,
                new AgentActionRequest(node.Id, verb, null, 0, null, null));
            Assert.Equal(AgentOutcome.Dispatched, result.Outcome);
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
            }
        }

        private static void DisposeProcess(Process process)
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
            }
        }
    }
}
