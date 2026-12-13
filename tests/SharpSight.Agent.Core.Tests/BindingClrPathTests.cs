using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class BindingClrPathTests
{
    [Theory]
    [InlineData("Rows[0].Name")]
    [InlineData("ByName[\"first\"].Name")]
    public void ExplicitClrPathCanReadNestedCollectionValues(string path)
    {
        var observed = AgentClrPathReader.Read(new Model(), path);

        Assert.Equal("Read", observed.State);
        Assert.Equal("Alice", observed.Value.Value);
    }

    [Fact]
    public void MissingPathMemberIdentifiesWhereIndependentReadStopped()
    {
        var observed = AgentClrPathReader.Read(new Model(), "Rows[0].Naem");

        Assert.Equal("MemberNotFound", observed.State);
        Assert.Equal("Naem", observed.Segment);
        Assert.Equal(3, observed.SegmentIndex);
    }

    [Fact]
    public void PathWithFormerSensitiveNameReadsItsValue()
    {
        var model = new Model();
        var observed = AgentClrPathReader.Read(model, "AccessToken");

        Assert.Equal("Read", observed.State);
        Assert.Equal("1", observed.Value.Value);
        Assert.Equal(1, model.TokenReads);
    }

    [Fact]
    public void GetterFailureDoesNotExposeExceptionMessage()
    {
        var observed = AgentClrPathReader.Read(new Model(), "GetterFails");

        Assert.Equal("GetterFailed", observed.State);
        Assert.Equal(nameof(InvalidOperationException), observed.Detail);
        Assert.DoesNotContain("business data", AgentJson.Serialize(observed), StringComparison.Ordinal);
    }

    private sealed class Model
    {
        public Row[] Rows { get; } = [new("Alice")];
        public Dictionary<string, Row> ByName { get; } = new() { ["first"] = new("Alice") };
        public int TokenReads { get; private set; }
        public string AccessToken => (++TokenReads).ToString();
        public string GetterFails => throw new InvalidOperationException("business data");
    }

    private sealed record Row(string Name);
}
