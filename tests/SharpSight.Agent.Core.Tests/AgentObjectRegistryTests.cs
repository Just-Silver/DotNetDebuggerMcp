using System.Globalization;
using System.Runtime.CompilerServices;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// Phase 02：共享 CLR 对象身份——独立引用语法（32hex:object:正整数）、引用身份相等、
/// 弱引用不阻止回收、容量 1024 压力先清死引用再拒绝且编号不复用、跨实例/无效/已回收引用拒绝。
/// </summary>
public sealed class AgentObjectRegistryTests
{
    [Fact]
    public void CaptureReturnsIndependentReferenceGrammarResolvableToSameInstance()
    {
        var registry = NewRegistry();
        var target = new object();

        var captured = registry.Capture(target, "Model");

        Assert.Equal(AgentObjectReferenceStatus.Registered, captured.ReferenceStatus);
        Assert.NotNull(captured.Reference);
        var parts = captured.Reference!.Split(':');
        Assert.Equal(3, parts.Length);
        Assert.Equal(32, parts[0].Length);
        Assert.Equal("object", parts[1]);
        Assert.True(long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id));
        Assert.True(id > 0);
        Assert.True(ReferenceEquals(target, registry.Resolve(captured.Reference)));
    }

    [Fact]
    public void SameInstanceSharesOneReferenceWhileEqualContentInstancesDiffer()
    {
        var registry = NewRegistry();
        var first = new MutableModel { Name = "same" };
        var second = new MutableModel { Name = "same" };

        var one = registry.Capture(first, "Model");
        var two = registry.Capture(first, "Model");
        var other = registry.Capture(second, "Model");

        Assert.Equal(one.Reference, two.Reference);
        Assert.Equal(AgentObjectReferenceStatus.Registered, one.ReferenceStatus);
        Assert.Equal(AgentObjectReferenceStatus.Existing, two.ReferenceStatus);
        Assert.NotEqual(one.Reference, other.Reference);
        Assert.True(ReferenceEquals(first, registry.Resolve(one.Reference!)));
        Assert.True(ReferenceEquals(second, registry.Resolve(other.Reference!)));
    }

    [Fact]
    public void NullScalarAndValueTypesNeverConsumeReferences()
    {
        var registry = NewRegistry();

        var nullValue = registry.Capture(null, "Model");
        var scalar = registry.Capture(42, "Model");
        var boxed = registry.Capture(new DateOnly(2020, 1, 1), "Model");

        Assert.Null(nullValue.Reference);
        Assert.Null(nullValue.ReferenceStatus);
        Assert.Equal("Null", nullValue.Value.Kind);
        Assert.Null(scalar.Reference);
        Assert.Null(scalar.ReferenceStatus);
        Assert.Equal("Scalar", scalar.Value.Kind);
        // 值类型装箱实例身份不稳定，不发引用。
        Assert.Null(boxed.Reference);
    }

    [Fact]
    public void ForeignInstanceReferenceIsRejected()
    {
        var mine = NewRegistry();
        var foreign = NewRegistry();
        var reference = foreign.Capture(new object(), "Model").Reference!;

        var rejected = Assert.Throws<AgentOperationException>(() => mine.Resolve(reference));

        Assert.Contains("其他实例", rejected.Message, StringComparison.Ordinal);
        Assert.Equal(AgentOutcome.Rejected, rejected.Outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-reference")]
    [InlineData("0000000000000000000000000000000:object:1")]
    [InlineData("000000000000000000000000000000000:object:1")]
    [InlineData("00000000000000000000000000000000:object:0")]
    [InlineData("00000000000000000000000000000000:object:-1")]
    [InlineData("00000000000000000000000000000000:object:seven")]
    [InlineData("00000000000000000000000000000000:obj:1")]
    [InlineData("00000000000000000000000000000000:object:1:extra")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz:object:1")]
    [InlineData("00000000000000000000000000000000:object:9223372036854775808")]
    public void MalformedReferenceGrammarIsRejected(string reference)
    {
        var registry = NewRegistry();

        var rejected = Assert.Throws<AgentOperationException>(() => registry.Resolve(reference));

        Assert.Contains("格式无效", rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownAndCollectedReferencesAreRejectedAsExpired()
    {
        var registry = NewRegistry();
        var unknown = Assert.Throws<AgentOperationException>(
            () => registry.Resolve($"{registry.InstanceId}:object:999"));
        Assert.Contains("已失效", unknown.Message, StringComparison.Ordinal);

        var collected = CaptureTransient(registry);
        Collect();
        var expired = Assert.Throws<AgentOperationException>(() => registry.Resolve(collected));
        Assert.Contains("已失效", expired.Message, StringComparison.Ordinal);
        // 压力清理：死条目在下次登记前被回收，编号继续增长不复用。
        var next = registry.Capture(new object(), "Model");
        Assert.Equal(2L, ParseId(next.Reference!));
        Assert.Equal(1, registry.LiveCount);
    }

    [Fact]
    public void CapacityRejectsNewRegistrationWithoutReusingIdsAfterReclaimingDeadEntries()
    {
        var registry = NewRegistry();
        var keep = new object?[AgentObjectRegistry.MaxLiveEntries];
        for (var i = 0; i < keep.Length; i++)
        {
            keep[i] = new object();
            Assert.Equal(AgentObjectReferenceStatus.Registered,
                registry.Capture(keep[i]!, "Model").ReferenceStatus);
        }
        Assert.Equal(AgentObjectRegistry.MaxLiveEntries, registry.LiveCount);

        var rejected = registry.Capture(new object(), "Model");
        Assert.Equal(AgentObjectReferenceStatus.CapacityReached, rejected.ReferenceStatus);
        Assert.Null(rejected.Reference);

        keep[0] = null;
        Collect();
        var afterSpace = registry.Capture(new object(), "Model");
        Assert.Equal(AgentObjectReferenceStatus.Registered, afterSpace.ReferenceStatus);
        Assert.Equal((long)AgentObjectRegistry.MaxLiveEntries + 1, ParseId(afterSpace.Reference!));
        Assert.Equal(AgentObjectRegistry.MaxLiveEntries, registry.LiveCount);
    }

    [Fact]
    public void ScalarIdentityIsIssuedOnlyWhenExplicitlyRequested()
    {
        var registry = NewRegistry();
        var text = "Alice";
        object boxed = 42;

        var normal = registry.Capture(text, "DataContext");
        var withIdentity = registry.Capture(text, "DataContext", includeScalarReference: true);
        var boxedIdentity = registry.Capture(boxed, "DataContext", includeScalarReference: true);
        var again = registry.Capture(text, "DataContext", includeScalarReference: true);

        // 默认只给安全值：普通捕获不为标量发引用，避免一次读取造大量临时 ID。
        Assert.Null(normal.Reference);
        Assert.Equal(AgentObjectReferenceStatus.Registered, withIdentity.ReferenceStatus);
        Assert.True(ReferenceEquals(text, registry.Resolve(withIdentity.Reference!)));
        Assert.Equal(AgentObjectReferenceStatus.Registered, boxedIdentity.ReferenceStatus);
        Assert.True(ReferenceEquals(boxed, registry.Resolve(boxedIdentity.Reference!)));
        Assert.Equal(withIdentity.Reference, again.Reference);
        Assert.Equal(AgentObjectReferenceStatus.Existing, again.ReferenceStatus);
    }

    [Fact]
    public void OverlongScalarValuesAreOmittedOrTruncatedWithoutReference()
    {
        var registry = NewRegistry();
        var overlong = new string('x', 9000);
        var truncated = new string('y', 600);
        var secret = "ghp_" + new string('x', 24);

        var omitted = registry.Capture(overlong, "DataContext", includeScalarReference: true);
        var cut = registry.Capture(truncated, "DataContext", includeScalarReference: true);
        var captured = registry.Capture(secret, "DataContext", includeScalarReference: true);

        // 过长值（截断/省略）不发引用；凭据形态内容按普通标量原样保留。
        Assert.Equal("Omitted", omitted.Value.Kind);
        Assert.Null(omitted.Reference);
        Assert.Equal("Truncated", cut.Value.Kind);
        Assert.Null(cut.Reference);
        Assert.Equal("Scalar", captured.Value.Kind);
        Assert.NotNull(captured.Reference);
        Assert.Equal(AgentObjectReferenceStatus.Registered, captured.ReferenceStatus);
        Assert.Equal(captured.Reference, registry.Capture(secret, "DataContext").Reference);
    }

    private static AgentObjectRegistry NewRegistry() => new(Guid.NewGuid().ToString("N"));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string CaptureTransient(AgentObjectRegistry registry)
        => registry.Capture(new object(), "Model").Reference!;

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static long ParseId(string reference)
        => long.Parse(reference[(reference.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture);

    private sealed class MutableModel { public string Name { get; set; } = ""; }
}
