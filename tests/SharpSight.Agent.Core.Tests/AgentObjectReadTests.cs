using System.Text;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// Phase 02：主动读取——引用三类拒绝、路径语法与保护复用（机制证据 + 叶子引用）、
/// 显式实例字段、受控分页与分页界限（先于应用代码校验）、
/// 延迟序列只在显式分页时枚举且扫描有界、集合变化只回状态与类型。
/// </summary>
public sealed class AgentObjectReadTests
{
    [Fact]
    public void InvalidForeignAndExpiredReferencesAreRejected()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var foreign = NewRegistry();
        var foreignRef = foreign.Capture(new object(), "Model").Reference!;
        var expiredRef = CaptureTransient(registry);
        Collect();

        Assert.Equal("InvalidReference",
            inspection.Read(new AgentObjectReadRequest("broken")).State);
        Assert.Equal("CrossInstanceReference",
            inspection.Read(new AgentObjectReadRequest(foreignRef, Path: "Name")).State);
        Assert.Equal("ExpiredReference",
            inspection.Read(new AgentObjectReadRequest(expiredRef, Path: "Name")).State);
    }

    [Fact]
    public void PathReadKeepsExecutionMechanismEvidenceAndCapturesLeafIdentity()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        var profile = inspection.Read(new AgentObjectReadRequest(reference, Path: "Profile"));

        Assert.Equal("Read", profile.State);
        Assert.Equal("Path", profile.Mechanism);
        Assert.NotNull(profile.Value!.Reference);
        Assert.Equal(AgentObjectReferenceStatus.Registered, profile.Value.ReferenceStatus);
        Assert.IsType<Profile>(registry.Resolve(profile.Value.Reference!));
        Assert.Equal(1, model.ProfileReads);

        var name = inspection.Read(new AgentObjectReadRequest(reference, Path: "Name"));
        Assert.Equal("Read", name.State);
        Assert.Equal("Alice", name.Value!.Value.Value);
        Assert.Null(name.Value.Reference);
        Assert.Equal(1, model.NameReads);
    }

    [Fact]
    public void PathWithFormerSensitiveNameReadsNormally()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        var result = inspection.Read(new AgentObjectReadRequest(reference, Path: "AccessToken"));

        Assert.Equal("Read", result.State);
        Assert.Equal("never-read", result.Value!.Value.Value);
        Assert.Equal(1, model.TokenReads);
    }

    [Fact]
    public void GetterFailureReturnsOnlyStateAndExceptionTypeName()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        var result = inspection.Read(new AgentObjectReadRequest(reference, Path: "Boom"));

        Assert.Equal("GetterFailed", result.State);
        Assert.Equal("InvalidOperationException", result.Detail);
        Assert.DoesNotContain("boom-secret", AgentJson.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitInstanceFieldReadSupportsPrivateFieldsAndRejectsStaticOrMissing()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        var code = inspection.Read(new AgentObjectReadRequest(reference, Field: "_code"));
        Assert.Equal("Read", code.State);
        Assert.Equal("Field", code.Mechanism);
        Assert.Equal("hidden-code", code.Value!.Value.Value);
        Assert.Null(code.Value.Reference);

        var tag = inspection.Read(new AgentObjectReadRequest(reference, Field: "Tag"));
        Assert.Equal("Read", tag.State);
        Assert.Equal("Field", tag.Mechanism);
        Assert.Equal("tag", tag.Value!.Value.Value);

        Assert.Equal("NotInstanceField",
            inspection.Read(new AgentObjectReadRequest(reference, Field: "StaticTag")).State);
        Assert.Equal("FieldNotFound",
            inspection.Read(new AgentObjectReadRequest(reference, Field: "MissingField")).State);

        var notField = inspection.Read(new AgentObjectReadRequest(reference, Field: "AccessToken"));
        Assert.Equal("FieldNotFound", notField.State);
        Assert.Equal(0, model.TokenReads);
    }

    [Fact]
    public void MissingOrAmbiguousTargetIsRejected()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        Assert.Equal("TargetRequired",
            inspection.Read(new AgentObjectReadRequest(reference)).State);
        Assert.Equal("TargetAmbiguous",
            inspection.Read(new AgentObjectReadRequest(reference, Path: "Name", Field: "Tag")).State);
    }

    [Fact]
    public void PagingReturnsRequestedWindowWithTotalsAndHasMore()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        var page = inspection.Read(new AgentObjectReadRequest(reference, Path: "Numbers", Offset: 1, Limit: 2));

        Assert.Equal("Read", page.State);
        Assert.Equal("Path", page.Mechanism);
        Assert.NotNull(page.Value!.Reference);
        Assert.Equal(2, page.Items!.Count);
        Assert.Equal("2", page.Items[0].Value.Value);
        Assert.Equal("3", page.Items[1].Value.Value);
        Assert.Null(page.Items[0].Reference);
        Assert.Equal(1, page.Paging!.Offset);
        Assert.Equal(2, page.Paging.Limit);
        Assert.Equal(2, page.Paging.Returned);
        Assert.Equal(5, page.Paging.Total);
        Assert.True(page.Paging.HasMore);
        Assert.Equal<int?>(3, page.Paging.NextOffset);

        var tail = inspection.Read(new AgentObjectReadRequest(reference, Path: "Numbers", Offset: 4, Limit: 2));
        Assert.Equal("5", Assert.Single(tail.Items!).Value.Value);
        Assert.Equal(5, tail.Paging!.Total);
        Assert.False(tail.Paging.HasMore);
        Assert.Null(tail.Paging.NextOffset);

        var beyond = inspection.Read(new AgentObjectReadRequest(reference, Path: "Numbers", Offset: 10));
        Assert.Empty(beyond.Items!);
        Assert.Equal(0, beyond.Paging!.Returned);
        Assert.False(beyond.Paging.HasMore);
        Assert.Null(beyond.Paging.NextOffset);
    }

    [Fact]
    public void PagingBoundsAreValidatedBeforeAnyBusinessCodeRuns()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        Assert.Equal("LimitOutOfRange",
            inspection.Read(new AgentObjectReadRequest(reference, Path: "Name", Offset: 0, Limit: 101)).State);
        Assert.Equal(0, model.NameReads);
        Assert.Equal("OffsetOutOfRange",
            inspection.Read(new AgentObjectReadRequest(reference, Path: "Name", Offset: 2000)).State);
        Assert.Equal(0, model.NameReads);
        Assert.Equal("OffsetOutOfRange",
            inspection.Read(new AgentObjectReadRequest(reference, Path: "Name", Offset: -1)).State);
        Assert.Equal(0, model.NameReads);
    }

    [Fact]
    public void PagingNonSequenceResultsIsRejectedAfterTheRead()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        var nonSequence = inspection.Read(new AgentObjectReadRequest(reference, Path: "Name", Offset: 0));
        Assert.Equal("PagingUnsupported", nonSequence.State);
        Assert.Equal(1, model.NameReads);

        var nullLeaf = inspection.Read(new AgentObjectReadRequest(reference, Path: "Optional", Offset: 0));
        Assert.Equal("PagingUnsupported", nullLeaf.State);
    }

    [Fact]
    public void LazySequenceIsEnumeratedOnlyWhenExplicitPagingIsRequested()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        var whole = inspection.Read(new AgentObjectReadRequest(reference, Path: "Lazy"));
        Assert.Equal("Read", whole.State);
        Assert.NotNull(whole.Value!.Reference);
        Assert.Null(whole.Items);
        Assert.Null(whole.Paging);
        Assert.Equal(0, model.LazyEnumerations);

        var page = inspection.Read(new AgentObjectReadRequest(reference, Path: "Lazy", Offset: 0, Limit: 2));
        Assert.Equal(2, page.Items!.Count);
        Assert.True(page.Paging!.HasMore);
        Assert.Equal<int?>(2, page.Paging.NextOffset);
        Assert.Equal(1, model.LazyEnumerations);

        var deep = inspection.Read(new AgentObjectReadRequest(reference, Path: "Lazy", Offset: 1000, Limit: 2));
        Assert.Equal(2, deep.Items!.Count);
        Assert.Equal("1000", deep.Items[0].Value.Value);
        Assert.Equal("1001", deep.Items[1].Value.Value);
        Assert.True(deep.Paging!.HasMore);
        Assert.Equal<int?>(1002, deep.Paging.NextOffset);
        Assert.Equal(2, model.LazyEnumerations);

        var rejected = inspection.Read(new AgentObjectReadRequest(reference, Path: "Lazy", Offset: 1025));
        Assert.Equal("OffsetOutOfRange", rejected.State);
        Assert.Equal(2, model.LazyEnumerations);
        Assert.Equal(3, model.LazyGets);

        var atLimit = inspection.Read(new AgentObjectReadRequest(reference, Path: "Lazy", Offset: 1024, Limit: 1));
        Assert.Equal("1024", Assert.Single(atLimit.Items!).Value.Value);
        Assert.False(atLimit.Paging!.HasMore);
        Assert.Null(atLimit.Paging.NextOffset);
        Assert.Contains(atLimit.Notes!, note => note.Contains("扫描上限", StringComparison.Ordinal));
    }

    [Fact]
    public void CollectionMutationDuringPagingReportsEnumerationFailureWithoutLeakingMessages()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;

        var result = inspection.Read(new AgentObjectReadRequest(reference, Path: "Mutating", Offset: 0, Limit: 5));

        Assert.Equal("EnumerationFailed", result.State);
        Assert.Equal("InvalidOperationException", result.Detail);
        Assert.Null(result.Items);
        Assert.DoesNotContain("mutation-secret", AgentJson.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitOffsetPagesRootCollectionWithoutTouchingGetters()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var children = new List<Profile> { new(), new(), new(), new() };
        var reference = registry.Capture(children, "Model").Reference!;

        var page = inspection.Read(new AgentObjectReadRequest(reference, Offset: 1, Limit: 2));

        Assert.Equal("Read", page.State);
        Assert.Equal("Root", page.Mechanism);
        Assert.Equal(2, page.Items!.Count);
        Assert.NotNull(page.Items[0].Reference);
        Assert.IsType<Profile>(registry.Resolve(page.Items[0].Reference!));
        Assert.Equal(4, page.Paging!.Total);
        Assert.Equal(1, page.Paging.Offset);
        Assert.True(page.Paging.HasMore);
        Assert.Equal<int?>(3, page.Paging.NextOffset);
    }

    [Fact]
    public void ByteBudgetTruncatesItemPageAndReportsRealNextOffset()
    {
        var registry = NewRegistry();
        var model = new ReadModel();
        var reference = registry.Capture(model, "Model").Reference!;
        var request = new AgentObjectReadRequest(reference, Path: "Numbers", Offset: 0, Limit: 100);

        var full = new AgentObjectInspection(registry, maxResultBytes: int.MaxValue).Read(request);
        var budget = ByteSize(full) * 9 / 10;
        var cut = new AgentObjectInspection(registry, maxResultBytes: budget).Read(request);

        Assert.True(ByteSize(cut) <= budget);
        Assert.Equal(5, cut.Paging!.Total);
        Assert.True(cut.Paging.Returned >= 1);
        Assert.True(cut.Paging.Returned < full.Paging!.Returned);
        Assert.Equal<int?>(cut.Paging.Offset + cut.Paging.Returned, cut.Paging.NextOffset);
        Assert.True(cut.Paging.HasMore);
    }

    private static int ByteSize<T>(T value)
        => Encoding.UTF8.GetByteCount(AgentJson.Serialize(value));

    private static AgentObjectRegistry NewRegistry() => new(Guid.NewGuid().ToString("N"));

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string CaptureTransient(AgentObjectRegistry registry)
        => registry.Capture(new object(), "Model").Reference!;

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private sealed class ReadModel
    {
        private readonly Profile _profile = new();
#pragma warning disable CS0414 // 私有字段只经反射显式读取，源码内无引用
        private string _code = "hidden-code";
#pragma warning restore CS0414
        public int ProfileReads, NameReads, TokenReads, LazyGets, LazyEnumerations;

        public Profile Profile { get { ProfileReads++; return _profile; } }
        public string Name { get { NameReads++; return "Alice"; } }
        public string AccessToken { get { TokenReads++; return "never-read"; } }
        public string Tag = "tag";
        public static string StaticTag = "static-tag";
        public List<int> Numbers { get; } = [1, 2, 3, 4, 5];
        public string? Optional => null;
        public string Boom { get { throw new InvalidOperationException("boom-secret-message"); } }
        public IEnumerable<int> Lazy { get { LazyGets++; return LazyCore(); } }
        public IEnumerable<int> Mutating => MutatingCore();

        private IEnumerable<int> LazyCore()
        {
            LazyEnumerations++;
            for (var i = 0; i < 5000; i++) yield return i;
        }

        private static IEnumerable<int> MutatingCore()
        {
            yield return 1;
            yield return 2;
            throw new InvalidOperationException("mutation-secret-message");
        }
    }

    private sealed class Profile { public string Label { get; } = "nested"; }
}
