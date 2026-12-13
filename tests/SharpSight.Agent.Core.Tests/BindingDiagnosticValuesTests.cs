using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class BindingDiagnosticValuesTests
{
    [Theory]
    [InlineData("Credentials.AccessToken", "a secret value")]
    [InlineData("Text", "Bearer ABCDEF0123456789")]
    public void DiagnosticValueKeepsScalarContentForFormerSensitiveNames(string property, string value)
    {
        var observed = AgentDiagnosticValues.Capture(property, value);

        Assert.Equal("Scalar", observed.Kind);
        Assert.Equal(value, observed.Value);
        Assert.Contains(value, AgentJson.Serialize(observed), StringComparison.Ordinal);
    }

    [Fact]
    public void DescribingComplexValuesDoesNotInvokeBusinessToString()
    {
        var observed = AgentDiagnosticValues.Capture("DataContext", new ViewModel());

        Assert.Equal("Object", observed.Kind);
        Assert.EndsWith("ViewModel", observed.Type, StringComparison.Ordinal);
        Assert.Null(observed.Value);
    }

    private sealed class ViewModel
    {
        public override string ToString() => throw new InvalidOperationException();
    }
}
