using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>日志展示合成规则：原始模板按 .NET 原生复合格式渲染，只格式化类型化标量，绝不 ToString 任意对象。</summary>
public sealed class AgentRuntimeLogTextTests
{
    [Fact]
    public void ScalarsAreSubstitutedButObjectsKeepTheirPlaceholder()
    {
        var text = AgentRuntimeLogText.Format("Loaded {Count} items for {Name} from {Holder}",
            [AgentRuntimeLogText.Capture(5), AgentRuntimeLogText.Capture("alice"),
                AgentRuntimeLogText.Capture(new object())]);

        Assert.Equal("Loaded 5 items for alice from {Holder}", text);
    }

    [Fact]
    public void FormatSpecifiersAlignmentAndEscapesFollowTheOriginalTemplate()
    {
        var text = AgentRuntimeLogText.Format("{{Literal}} {0} {1:0.00} {2,5}",
            [AgentRuntimeLogText.Capture("x"), AgentRuntimeLogText.Capture(3.5), AgentRuntimeLogText.Capture(2)]);

        Assert.Equal("{Literal} x 3.50     2", text);
    }

    [Fact]
    public void ActualNullUnobservableObjectAndMissingArgumentsAreDistinguished()
    {
        var text = AgentRuntimeLogText.Format("{NullArg} {Holder} {Missing}",
            [AgentRuntimeLogText.Capture(null), AgentRuntimeLogText.Capture(new object())]);

        Assert.Equal("null {Holder} {Missing}", text);
        Assert.Equal("a {1}", AgentRuntimeLogText.Format("{0} {1}", [AgentRuntimeLogText.Capture("a")]));
    }

    [Fact]
    public void OversizedStringArgumentsAreBoundedAndMarkedTruncated()
    {
        var argument = AgentRuntimeLogText.Capture(new string('a', 600));

        Assert.Equal(AgentDiagnosticLabels.Scalar, argument.Kind);
        Assert.True(argument.Truncated);
        Assert.Equal(AgentRuntimeLogText.MaxArgumentChars, argument.Value!.Length);
        var text = AgentRuntimeLogText.Format("{Payload}", [argument]);
        Assert.EndsWith("…", text);
        Assert.Equal(AgentRuntimeLogText.MaxArgumentChars + 1, text.Length);
    }

    [Fact]
    public void EnumAndTimeValuesUseInvariantTextAndHonorFormatSpecifiers()
    {
        var state = AgentRuntimeLogText.Capture(DayOfWeek.Monday);
        var when = AgentRuntimeLogText.Capture(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        Assert.Equal("Monday at 2026-01-02T03:04:05.0000000Z",
            AgentRuntimeLogText.Format("{State} at {When}", [state, when]));
        Assert.Equal("Monday at 03:04", AgentRuntimeLogText.Format("{State} at {When:HH:mm}", [state, when]));
    }

    [Fact]
    public void UnpairedBraceIsKeptVerbatimWithoutThrowing()
    {
        Assert.Equal("broken {template", AgentRuntimeLogText.Format("broken {template", null));
        Assert.Equal("trailing }", AgentRuntimeLogText.Format("trailing }", null));
        Assert.Equal("broken {template", AgentRuntimeLogText.Format("broken {template", [AgentRuntimeLogText.Capture(1)]));
        Assert.Equal("trailing }", AgentRuntimeLogText.Format("trailing }", [AgentRuntimeLogText.Capture(1)]));
    }

    [Fact]
    public void TemplateWithoutArgumentsIsAnAlreadyComposedMessageAndKeptVerbatim()
    {
        Assert.Equal("use {{x}} syntax", AgentRuntimeLogText.Format("use {{x}} syntax", []));
        Assert.Equal("value {A}", AgentRuntimeLogText.Format("value {A}", []));
    }
}
