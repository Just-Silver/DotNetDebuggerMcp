using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Windows.Input;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// Phase 02：对象元数据检查——基类/接口/公开成员/访问级别/重写/泛型、通知与命令能力的声明形状、
/// 模块 MVID+路径+token+加载上下文、Kind 过滤与分页界限、粘性敏感整体脱敏、
/// Auto 元数据界限（不执行 Getter/索引器/枚举器/ToString、不实例化 Attribute）。
/// </summary>
public sealed class AgentObjectInspectionTests
{
    [Fact]
    public void InspectReportsBaseInterfacesPublicMembersAccessOverridesAndGenerics()
    {
        var inspection = New(out _);
        var model = new SampleViewModel();
        var type = typeof(SampleViewModel);

        var result = inspection.Inspect(model, new AgentObjectInspectRequest());

        Assert.Equal("Inspected", result.State);
        Assert.Equal("all", result.Kind);
        Assert.NotNull(result.Self);
        Assert.Equal(AgentObjectReferenceStatus.Registered, result.Self!.ReferenceStatus);
        Assert.NotNull(result.Type);
        Assert.Contains(typeof(SampleBase).FullName!, result.Type!.BaseTypes);
        Assert.Contains(typeof(INotifyPropertyChanged).FullName!, result.Type.Interfaces);
        Assert.Contains(typeof(IRefreshable).FullName!, result.Type.Interfaces);
        Assert.Equal("Private", result.Type.Access);
        Assert.Contains(AgentObjectInspection.AutoMetadataBoundary, result.Notes!);

        var members = result.Members!;
        Assert.NotEmpty(members);
        var tag = Assert.Single(members, m => m.Name == "Tag");
        Assert.Equal("field", tag.Kind);
        Assert.Equal("Public", tag.Access);
        Assert.Equal("System.String", tag.Type);
        Assert.False(tag.IsStatic);
        Assert.StartsWith("0x04", tag.Token, StringComparison.Ordinal);

        var title = Assert.Single(members, m => m.Name == "Title");
        Assert.Equal("property", title.Kind);
        Assert.True(title.IsOverride);

        var echo = Assert.Single(members, m => m.Name == "Echo");
        Assert.Equal("method", echo.Kind);
        Assert.Equal(1, echo.GenericArity);
        Assert.Equal(new[] { "T" }, echo.Parameters);
        Assert.StartsWith("0x06", echo.Token, StringComparison.Ordinal);

        var item = Assert.Single(members, m => m.Name == "Item");
        Assert.Equal(new[] { "System.Int32" }, item.IndexParameters);

        var shared = Assert.Single(members, m => m.Name == "SharedStatic");
        Assert.True(shared.IsStatic);

        // 成员 token 与其自身模块 MVID 成对定位；属性记录访问器存在性与可见性。
        Assert.Equal(type.Module.ModuleVersionId.ToString("D"), tag.ModuleMvid);
        Assert.Equal(type.Assembly.FullName, tag.Assembly);
        Assert.Equal("Public", title.GetAccess);
        Assert.Equal("Public", title.SetAccess);
        Assert.Null(Assert.Single(members, m => m.Name == "Scores").SetAccess);
        var getType = Assert.Single(members, m => m.Name == "GetType");
        Assert.NotNull(getType.ModuleMvid);
        Assert.NotEqual(type.Module.ModuleVersionId.ToString("D"), getType.ModuleMvid);

        Assert.Contains(members, m => m.Name == "Refresh");
        Assert.Contains(members, m => m.Name == "Clicked");
        Assert.Contains(members, m => m.Name == "Raised");
        Assert.DoesNotContain(members, m => m.Name.StartsWith("get_", StringComparison.Ordinal)
            || m.Name.StartsWith("add_", StringComparison.Ordinal));
        Assert.DoesNotContain(members, m => m.Name == "Raise");
    }

    [Fact]
    public void InspectNeverExecutesGettersEnumeratorsToStringOrAttributeInstances()
    {
        var inspection = New(out _);
        var model = new SampleViewModel();
        var lazy = new LazySequence();

        inspection.Inspect(model, new AgentObjectInspectRequest());
        inspection.Inspect(model, new AgentObjectInspectRequest(Kind: "type"));
        inspection.Inspect(model, new AgentObjectInspectRequest(Kind: "capabilities"));
        inspection.Inspect(lazy, new AgentObjectInspectRequest());

        Assert.Equal(0, Counters.Reads);
        Assert.Equal(0, Counters.IndexerGets);
        Assert.Equal(0, Counters.LazyGets);
        Assert.Equal(0, Counters.EchoCalls);
        Assert.Equal(0, Counters.ToStringCalls);
        Assert.Equal(0, Counters.RefreshCalls);
        Assert.Equal(0, Counters.AttributeCtor);
        Assert.Equal(0, lazy.Enumerations);
    }

    [Fact]
    public void CapabilitiesReportDeclaredShapeAndBoundaryNote()
    {
        var inspection = New(out _);
        var model = new SampleViewModel();

        var result = inspection.Inspect(model, new AgentObjectInspectRequest(Kind: "capabilities"));

        Assert.Equal("Inspected", result.State);
        Assert.True(result.Capabilities!.NotifyPropertyChanged);
        Assert.False(result.Capabilities.NotifyCollectionChanged);
        Assert.False(result.Capabilities.IsCommand);
        Assert.Contains("Save", result.Capabilities.CommandProperties);
        Assert.Contains("SharedCommand", result.Capabilities.CommandFields);
        Assert.Contains(AgentObjectInspection.AutoMetadataBoundary, result.Notes!);
    }

    [Fact]
    public void ModuleMetadataCarriesMvidPathTokenAndLoadContext()
    {
        var inspection = New(out _);
        var type = typeof(SampleViewModel);

        var result = inspection.Inspect(new SampleViewModel(), new AgentObjectInspectRequest(Kind: "type"));

        Assert.Equal("Inspected", result.State);
        Assert.Equal(type.Module.ModuleVersionId.ToString("D"), result.Module!.Mvid);
        Assert.Equal($"0x{type.MetadataToken:X8}", result.Module.Token);
        Assert.False(string.IsNullOrEmpty(result.Module.Path));
        Assert.False(string.IsNullOrEmpty(result.Module.LoadContext));
        Assert.False(result.Module.IsDynamic);
        Assert.Equal(type.Assembly.FullName, result.Module.Assembly);
    }

    [Fact]
    public void KindFilterAndPagingBoundsControlMemberOutput()
    {
        var inspection = New(out _);
        var model = new SampleViewModel();

        var fields = inspection.Inspect(model, new AgentObjectInspectRequest(Kind: "field"));
        Assert.Equal("Inspected", fields.State);
        Assert.NotEmpty(fields.Members!);
        Assert.All(fields.Members!, m => Assert.Equal("field", m.Kind));

        var typeOnly = inspection.Inspect(model, new AgentObjectInspectRequest(Kind: "type"));
        Assert.Empty(typeOnly.Members!);
        Assert.Null(typeOnly.Capabilities);

        var unknown = inspection.Inspect(model, new AgentObjectInspectRequest(Kind: "bogus"));
        Assert.Equal("UnsupportedKind", unknown.State);
        Assert.Contains("kind", unknown.Detail, StringComparison.Ordinal);

        var firstPage = inspection.Inspect(model, new AgentObjectInspectRequest(Offset: 0, Limit: 3));
        Assert.Equal(3, firstPage.Members!.Count);
        Assert.True(firstPage.Paging!.HasMore);
        Assert.True(firstPage.Paging.Total > 3);
        Assert.Equal(3, firstPage.Paging.Returned);
        Assert.Equal<int?>(3, firstPage.Paging.NextOffset);

        var lastPage = inspection.Inspect(model,
            new AgentObjectInspectRequest(Offset: firstPage.Paging.Total!.Value, Limit: 3));
        Assert.Empty(lastPage.Members!);
        Assert.False(lastPage.Paging!.HasMore);
        Assert.Null(lastPage.Paging.NextOffset);

        Assert.Equal("LimitOutOfRange",
            inspection.Inspect(model, new AgentObjectInspectRequest(Limit: 101)).State);
        Assert.Equal("OffsetOutOfRange",
            inspection.Inspect(model, new AgentObjectInspectRequest(Offset: -1)).State);
    }

    [Fact]
    public void CyclicObjectInspectRunsNoGetterAndReadReturnsSameIdentity()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var cycle = new CyclicModel();
        cycle.Self = cycle;

        var inspected = inspection.Inspect(cycle, new AgentObjectInspectRequest());

        Assert.Equal("Inspected", inspected.State);
        Assert.Equal(0, cycle.SelfGets);
        var self = Assert.Single(inspected.Members!, m => m.Name == "Self");
        Assert.Contains("CyclicModel", self.Type, StringComparison.Ordinal);

        var reference = registry.Capture(cycle, "Model").Reference!;
        var read = inspection.Read(new AgentObjectReadRequest(reference, Path: "Self"));

        Assert.Equal("Read", read.State);
        Assert.Equal(inspected.Self!.Reference, read.Value!.Reference);
        Assert.Equal(1, cycle.SelfGets);
    }

    [Fact]
    public void ReferenceMismatchAgainstAnotherInstanceIsRejected()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var other = registry.Capture(new object(), "Model").Reference!;

        var result = inspection.Inspect(new SampleViewModel(),
            new AgentObjectInspectRequest(Reference: other));

        Assert.Equal("ReferenceMismatch", result.State);
        Assert.Null(result.Type);
    }

    [Fact]
    public void InspectRejectsInvalidForeignAndExpiredReferences()
    {
        var registry = NewRegistry();
        var inspection = new AgentObjectInspection(registry);
        var foreign = NewRegistry();
        var foreignRef = foreign.Capture(new object(), "Model").Reference!;
        var expiredRef = CaptureTransient(registry);
        Collect();

        Assert.Equal("InvalidReference", inspection.Inspect(new object(),
            new AgentObjectInspectRequest(Reference: "broken")).State);
        Assert.Equal("CrossInstanceReference", inspection.Inspect(new object(),
            new AgentObjectInspectRequest(Reference: foreignRef)).State);
        Assert.Equal("ExpiredReference", inspection.Inspect(new object(),
            new AgentObjectInspectRequest(Reference: expiredRef)).State);
    }

    [Fact]
    public void ByteBudgetTruncatesMemberPageAndReportsRealNextOffset()
    {
        var registry = NewRegistry();
        var model = new SampleViewModel();
        var full = new AgentObjectInspection(registry, maxResultBytes: int.MaxValue)
            .Inspect(model, new AgentObjectInspectRequest());
        var budget = ByteSize(full) * 3 / 4;

        var cut = new AgentObjectInspection(registry, maxResultBytes: budget)
            .Inspect(model, new AgentObjectInspectRequest());

        Assert.True(ByteSize(cut) <= budget);
        Assert.Equal(full.Paging!.Total, cut.Paging!.Total);
        Assert.True(cut.Paging.Returned >= 1);
        Assert.True(cut.Paging.Returned < full.Paging!.Returned);
        Assert.Equal<int?>(cut.Paging.Offset + cut.Paging.Returned, cut.Paging.NextOffset);
        Assert.True(cut.Paging.HasMore);

        // NextOffset 可继续：下一页从真实续读位置开始且仍有交付。
        var continuation = new AgentObjectInspection(registry, maxResultBytes: budget)
            .Inspect(model, new AgentObjectInspectRequest(Offset: cut.Paging.NextOffset!.Value));
        Assert.Equal(cut.Paging.NextOffset, continuation.Paging!.Offset);
        Assert.True(continuation.Paging.Returned >= 1);
    }

    [Fact]
    public void OversizedFirstMemberIsSkippedWithAdvancingNextOffset()
    {
        var registry = NewRegistry();
        var model = new SampleViewModel();
        var request = new AgentObjectInspectRequest();
        var probe = new AgentObjectInspection(registry, maxResultBytes: 1).Inspect(model, request);
        var skeletonBytes = ByteSize(probe);

        var skipped = new AgentObjectInspection(registry, maxResultBytes: skeletonBytes + 64)
            .Inspect(model, request);

        Assert.Equal(0, skipped.Paging!.Returned);
        Assert.Equal<int?>(1, skipped.Paging.NextOffset);
        Assert.True(skipped.Paging.HasMore);
        Assert.True(ByteSize(skipped) <= skeletonBytes + 64);
        Assert.Contains(skipped.Notes!, n => n.Contains("超出单页字节预算", StringComparison.Ordinal));
    }

    [Fact]
    public void HugeInterfaceListIsCappedWithNoteAndStaysWithinResultBudget()
    {
        var inspection = New(out _);
        var type = BuildTypeWithInterfaces(300);

        var result = inspection.Inspect(Activator.CreateInstance(type)!, new AgentObjectInspectRequest());

        Assert.Equal("Inspected", result.State);
        Assert.Equal(AgentObjectInspection.MaxMetadataListEntries, result.Type!.Interfaces.Count);
        Assert.Contains(result.Notes!, n => n.Contains("接口", StringComparison.Ordinal));
        Assert.True(ByteSize(result) <= AgentObjectInspection.MaxResultBytes);
    }

    [Fact]
    public void LargeUnicodeTypeEvidenceLeavesRoomForMemberPages()
    {
        var inspection = New(out _);
        var type = BuildTypeWithInterfaces(128, new string('长', 500), baseCount: 80);
        var result = inspection.Inspect(Activator.CreateInstance(type)!, new AgentObjectInspectRequest());

        Assert.Equal("Inspected", result.State);
        Assert.True(ByteSize(result) <= AgentObjectInspection.MaxResultBytes);
        Assert.NotEmpty(result.Members!);
        Assert.Contains(result.Notes!, note => note.Contains("类型清单受字节预算限制", StringComparison.Ordinal));
        Assert.NotNull(result.Module!.Mvid);
    }

    private static int ByteSize<T>(T value)
        => Encoding.UTF8.GetByteCount(AgentJson.Serialize(value));

    private static Type BuildTypeWithInterfaces(int count, string nameSuffix = "", int baseCount = 0)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("SharpSight.ObjectBudgetProbe"), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("main");
        var interfaces = new Type[count];
        for (var i = 0; i < count; i++)
        {
            var builder = module.DefineType($"I{i}{nameSuffix}",
                TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
            interfaces[i] = builder.CreateType()!;
        }
        var parent = typeof(object);
        for (var i = 0; i < baseCount; i++)
            parent = module.DefineType($"Base{i}{nameSuffix}", TypeAttributes.Public, parent).CreateType()!;
        var huge = module.DefineType("HugeType", TypeAttributes.Public, parent);
        foreach (var iface in interfaces)
        {
            huge.AddInterfaceImplementation(iface);
        }
        return huge.CreateType()!;
    }

    private static AgentObjectRegistry NewRegistry() => new(Guid.NewGuid().ToString("N"));

    private static AgentObjectInspection New(out AgentObjectRegistry registry)
    {
        registry = NewRegistry();
        return new AgentObjectInspection(registry);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string CaptureTransient(AgentObjectRegistry registry)
        => registry.Capture(new object(), "Model").Reference!;

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static class Counters
    {
        public static int Reads, IndexerGets, LazyGets, LazyEnumerations, EchoCalls;
        public static int ToStringCalls, RefreshCalls, AttributeCtor;
    }

    private sealed class CountingAttribute : Attribute
    {
        public CountingAttribute() => Counters.AttributeCtor++;
    }

#pragma warning disable CS0067 // 事件仅作为元数据形状存在，测试只检查声明不触发
    private abstract class SampleBase
    {
        public virtual string Title { get; set; } = "base";
        public event EventHandler? Raised;
        protected virtual void Raise() { }
    }

    private interface IRefreshable { void Refresh(); }

    [Counting]
    private sealed class SampleViewModel : SampleBase, INotifyPropertyChanged, IRefreshable
    {
        public string Tag = "tag";
        public static string SharedStatic = "shared";
        public static ICommand? SharedCommand = null;
        public ICommand? Save { get; set; }
        public override string Title { get; set; } = "title";
        public int Reads { get { Counters.Reads++; return 42; } }
        public Dictionary<string, int> Scores { get; } = new();
        public string this[int index] { get { Counters.IndexerGets++; return "indexed"; } }
        public IEnumerable<int> Lazy { get { Counters.LazyGets++; return LazyCore(); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        public event EventHandler? Clicked;

        public void Refresh() { Counters.RefreshCalls++; }
        public string Echo<T>(T value) { Counters.EchoCalls++; return "echo"; }
        protected override void Raise() { }
        public override string ToString() { Counters.ToStringCalls++; return "sample"; }

        private static IEnumerable<int> LazyCore()
        {
            Counters.LazyEnumerations++;
            for (var i = 0; i < 100; i++) yield return i;
        }
    }

#pragma warning restore CS0067

    private sealed class CyclicModel
    {
        private CyclicModel? _self;
        public int SelfGets;

        public CyclicModel? Self
        {
            get { SelfGets++; return _self; }
            set => _self = value;
        }
    }

    private sealed class LazySequence : IEnumerable<int>
    {
        public int Enumerations;

        public IEnumerator<int> GetEnumerator()
        {
            Enumerations++;
            for (var i = 0; i < 100; i++) yield return i;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
