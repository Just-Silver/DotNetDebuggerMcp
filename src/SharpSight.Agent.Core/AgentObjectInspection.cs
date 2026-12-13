using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Windows.Input;

namespace SharpSight.Agent.Core;

/// <summary>
/// 进程内对象元数据检查与主动读取。元数据只来自反射声明形状（Auto 元数据，界限见
/// <see cref="AutoMetadataBoundary"/>）；主动读取复用 <see cref="AgentClrPathReader"/> 的路径语法与保护，
/// 并支持引用根、显式实例字段与受控分页。
/// </summary>
public sealed class AgentObjectInspection
{
    /// <summary>单页上限（Inspect 与 Read 一致）。</summary>
    public const int MaxPageSize = 100;

    /// <summary>Read 分页允许的最大 Offset（扫描量上限 = Offset + Limit + 1）。</summary>
    public const int MaxScanOffset = 1024;

    /// <summary>单个结果序列化字节硬上限（UTF8 含 JSON）：低于请求帧 1MB 与响应帧 16MB，作为产品对象结果边界。</summary>
    public const int MaxResultBytes = 512 * 1024;

    /// <summary>单条元数据字符串上限（覆盖异常/巨大反射类型名与请求回显），超出截断并以 … 结尾。</summary>
    public const int MaxMetadataStringChars = 512;

    /// <summary>基类链/接口/泛型参数/命令清单的单表条目上限，超出截断并在 Notes 说明。</summary>
    public const int MaxMetadataListEntries = 128;

    /// <summary>Auto 元数据界限：随每次检查结果的 Notes 返回。</summary>
    public const string AutoMetadataBoundary =
        "Auto 元数据仅来自反射声明形状：不执行属性 Getter、索引器、枚举器与 ToString，不实例化 Attribute；" +
        "能力位只表示声明形态而非运行时取值；仅列出公开成员（不含访问器与构造器），索引器只报告签名；" +
        "单个结果受字节预算（MaxResultBytes）约束，分页以 NextOffset 给出真实续读位置。";

    private static readonly string UnknownTotalNote = "序列未提供计数，未全量枚举，Total 未知。";
    private const string OversizedFirstItemNote = "分页首项超出单页字节预算，已跳过。";
    private const string ScanLimitNote = "序列还有未返回内容，下一位置已超过扫描上限。";
    private const string TypeBudgetNote = "类型清单受字节预算限制，已省略基类、接口、泛型参数和命令成员清单。";

    private const BindingFlags PublicFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    private static readonly string[] AllMemberKinds = ["field", "property", "method", "event"];

    private readonly AgentObjectRegistry _registry;
    private readonly int _maxResultBytes;

    internal AgentObjectInspection(AgentObjectRegistry registry, int? maxResultBytes = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _maxResultBytes = Math.Max(1, maxResultBytes ?? MaxResultBytes);
    }

    /// <summary>检查对象元数据。</summary>
    public AgentObjectInspectResult Inspect(object value, AgentObjectInspectRequest request)
    {
        if (value is null) throw new ArgumentNullException(nameof(value));
        if (request.Reference is { } reference)
        {
            var mismatch = CheckReference(reference, value, request);
            if (mismatch is not null) return mismatch;
        }
        var kinds = ResolveKinds(request, out var kindError);
        if (kinds is null) return Error(request, "UnsupportedKind", Truncate(kindError!));
        if (request.Limit is < 1 or > MaxPageSize)
            return Error(request, "LimitOutOfRange",
                $"Limit 必须在 1 到 {MaxPageSize} 之间，当前为 {request.Limit}。");
        if (request.Offset < 0)
            return Error(request, "OffsetOutOfRange", "Offset 不能为负数。");
        return BuildResult(value, request, kinds);
    }

    /// <summary>按引用根主动读取：路径复用既有语法与保护、读显式实例字段，或（Offset 显式且无 path/field 时）直接分页根集合引用；分页界限先于应用代码校验。</summary>
    public AgentObjectReadResult Read(AgentObjectReadRequest request)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        var outcome = _registry.TryResolve(request.Reference, out var root);
        if (outcome != AgentObjectReferenceOutcome.Ok)
            return ReadError(OutcomeState(outcome), AgentObjectRegistry.DescribeOutcome(outcome));
        if (request.Path is not null && request.Field is not null)
            return ReadError("TargetAmbiguous", "path 与 field 只能指定一个。");
        if (request.Path is null && request.Field is null && request.Offset is null)
            return ReadError("TargetRequired", "请指定 path、field 或显式 Offset（分页根集合）。");
        if (request.Limit is < 1 or > MaxPageSize)
            return ReadError("LimitOutOfRange",
                $"Limit 必须在 1 到 {MaxPageSize} 之间，当前为 {request.Limit}。");
        if (request.Offset is { } offset && offset is < 0 or > MaxScanOffset)
            return ReadError("OffsetOutOfRange", $"Offset 必须在 0 到 {MaxScanOffset} 之间。");
        if (request.Path is { } path) return ReadPath(root, path, request);
        if (request.Field is { } field) return ReadField(root, field, request);
        return ReadRoot(root, request);
    }

    /// <summary>Offset 显式且无 path/field 时：不经 Getter 直接分页根集合引用，子项登记引用供继续展开。</summary>
    private AgentObjectReadResult ReadRoot(object root, AgentObjectReadRequest request)
    {
        var type = root.GetType();
        var label = type.FullName ?? type.Name;
        var captured = _registry.Capture(root, label);
        return ApplyPaging(new AgentObjectReadResult(
            State: "Read", Mechanism: "Root", Value: captured, Items: null, Paging: null),
            root, label, request);
    }

    /// <summary>
    /// 成员的真实运行时代码身份入口：给 <c>ICommand.GetInterfaceMap</c> 的实现方法等生成
    /// <see cref="AgentCodeIdentity"/>（MVID/路径/token/加载上下文来自活反射，磁盘核验不在 Core 内）。
    /// </summary>
    internal static AgentCodeIdentity? DescribeCodeIdentity(MemberInfo? member)
    {
        if (member is null) return null;
        try
        {
            var module = DescribeModule(member.Module, member);
            return new AgentCodeIdentity(
                Kind: KindOf(member), Name: member.Name,
                DeclaringType: member.DeclaringType is { } declaring ? FormatType(declaring) : null,
                Mvid: module.Mvid, Path: module.Path, Token: module.Token,
                LoadContext: module.LoadContext, Assembly: module.Assembly);
        }
        catch (Exception ex) when (NotFatal(ex))
        {
            return null;
        }
    }

    private AgentObjectInspectResult? CheckReference(string reference, object value, AgentObjectInspectRequest request)
    {
        var outcome = _registry.TryResolve(reference, out var target);
        if (outcome == AgentObjectReferenceOutcome.Ok)
            return ReferenceEquals(target, value) ? null
                : Error(request, "ReferenceMismatch", "引用指向的对象与检查对象不是同一实例。");
        return outcome switch
        {
            AgentObjectReferenceOutcome.CrossInstance =>
                Error(request, "CrossInstanceReference", AgentObjectRegistry.DescribeOutcome(outcome)),
            AgentObjectReferenceOutcome.Expired =>
                Error(request, "ExpiredReference", AgentObjectRegistry.DescribeOutcome(outcome)),
            _ => Error(request, "InvalidReference", AgentObjectRegistry.DescribeOutcome(outcome)),
        };
    }

    private static string[]? ResolveKinds(AgentObjectInspectRequest request, out string? error)
    {
        error = null;
        switch (request.Kind)
        {
            case "all": return AllMemberKinds;
            case "type":
            case "capabilities": return [];
            case "field":
            case "fields": return ["field"];
            case "property":
            case "properties": return ["property"];
            case "method":
            case "methods": return ["method"];
            case "event":
            case "events": return ["event"];
            default:
                error = $"不支持的 kind「{request.Kind}」；支持 all、type、capabilities、field、property、method、event。";
                return null;
        }
    }

    private AgentObjectInspectResult BuildResult(object value, AgentObjectInspectRequest request, string[] kinds)
    {
        var type = value.GetType();
        var members = kinds.Length == 0 ? [] : BuildMembers(type, kinds);
        var (typeInfo, typeTruncated) = BuildTypeInfo(type);
        AgentObjectCapabilities? capabilities = null;
        List<string>? capabilityTruncated = null;
        if (request.Kind is "all" or "capabilities")
            (capabilities, capabilityTruncated) = BuildCapabilities(type);

        var notes = new List<string> { AutoMetadataBoundary };
        var truncatedLists = typeTruncated is null
            ? capabilityTruncated
            : capabilityTruncated is null ? typeTruncated : [.. typeTruncated, .. capabilityTruncated];
        if (truncatedLists is not null)
            notes.Add($"部分清单超过 {MaxMetadataListEntries} 条，仅列出前 {MaxMetadataListEntries} 条：" +
                $"{string.Join("、", truncatedLists)}。");

        var total = members.Count;
        var window = members.Skip(request.Offset).Take(request.Limit).ToList();
        // 骨架按最大形态计量（空成员数组、分页最大占位、含跳过提示占位），
        // 最终结果的每个部分都不大于骨架对应项，保证序列化 ≤ 预算。
        var skeleton = new AgentObjectInspectResult(
            State: "Inspected", Kind: Truncate(request.Kind), NodeId: request.NodeId,
            Self: _registry.Capture(value, type.FullName ?? type.Name),
            Type: typeInfo, Module: DescribeModule(type.Module, type),
            Capabilities: capabilities, Members: [],
            Paging: new AgentObjectPage(request.Offset, request.Limit, window.Count, total, false, total),
            Notes: [.. notes, OversizedFirstItemNote]);

        var remaining = _maxResultBytes - SizeOf(skeleton);
        if (remaining < 0 && _maxResultBytes >= MaxResultBytes)
        {
            notes = [AutoMetadataBoundary, TypeBudgetNote];
            skeleton = skeleton with
            {
                Type = typeInfo with { BaseTypes = [], Interfaces = [], GenericArguments = [] },
                Capabilities = capabilities is null ? null : capabilities with { CommandProperties = [], CommandFields = [] },
                Notes = [.. notes, OversizedFirstItemNote],
            };
            remaining = _maxResultBytes - SizeOf(skeleton);
        }
        var kept = new List<AgentObjectMember>(window.Count);
        foreach (var member in window)
        {
            var cost = SizeOf(member) + 1; // 数组内逗号分隔符
            if (cost > remaining) break;
            kept.Add(member);
            remaining -= cost;
        }

        int? nextOffset;
        var skipped = kept.Count == 0 && window.Count > 0;
        if (skipped)
        {
            var next = request.Offset + 1;
            nextOffset = next < total ? next : null;
            notes.Add(OversizedFirstItemNote);
        }
        else if (kept.Count < window.Count)
            nextOffset = request.Offset + kept.Count;
        else
            nextOffset = request.Offset + window.Count < total ? request.Offset + window.Count : null;

        return skeleton with
        {
            Members = kept,
            Paging = new AgentObjectPage(request.Offset, request.Limit, kept.Count, total,
                nextOffset is not null, nextOffset),
            Notes = notes,
        };
    }

    private static List<AgentObjectMember> BuildMembers(Type type, string[] kinds)
    {
        var members = new List<AgentObjectMember>();
        foreach (var kind in kinds)
        {
            members.AddRange(EnumerateMembers(type, kind));
        }
        return members
            .OrderBy(m => RankOf(m.Kind))
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.DeclaringType, StringComparer.Ordinal)
            .ThenBy(m => m.Parameters is { Count: > 0 } p ? string.Join(",", p) : "", StringComparer.Ordinal)
            .ToList();
    }

    private static IEnumerable<AgentObjectMember> EnumerateMembers(Type type, string kind) => kind switch
    {
        "field" => type.GetFields(PublicFlags).Select(DescribeField),
        "property" => type.GetProperties(PublicFlags).Select(DescribeProperty),
        "method" => type.GetMethods(PublicFlags).Where(m => !m.IsSpecialName).Select(DescribeMethod),
        "event" => type.GetEvents(PublicFlags).Select(DescribeEvent),
        _ => [],
    };

    private static int RankOf(string kind) => kind switch
    {
        "field" => 0, "property" => 1, "method" => 2, "event" => 3, _ => 4,
    };

    private static AgentObjectMember DescribeField(FieldInfo field) => new(
        Kind: "field", Name: Truncate(field.Name),
        Access: Visibility(field.IsPublic, field.IsFamily, field.IsAssembly,
            field.IsFamilyOrAssembly, field.IsFamilyAndAssembly),
        DeclaringType: field.DeclaringType is { } declaring ? FormatType(declaring) : null,
        Type: FormatType(field.FieldType),
        Parameters: null, IndexParameters: null,
        IsStatic: field.IsStatic, IsVirtual: false, IsAbstract: false, IsOverride: false,
        GenericArity: 0, Token: TokenOf(field), ModuleMvid: MvidOf(field),
        Assembly: AssemblyNameOf(field));

    private static AgentObjectMember DescribeProperty(PropertyInfo property)
    {
        var indexParameters = property.GetIndexParameters();
        var accessor = property.GetMethod ?? property.SetMethod;
        return new AgentObjectMember(
            Kind: "property", Name: Truncate(property.Name),
            Access: PropertyAccess(property),
            DeclaringType: property.DeclaringType is { } declaring ? FormatType(declaring) : null,
            Type: FormatType(property.PropertyType),
            Parameters: null,
            IndexParameters: indexParameters.Length > 0
                ? indexParameters.Select(p => FormatType(p.ParameterType)).ToArray() : null,
            IsStatic: accessor?.IsStatic == true,
            IsVirtual: accessor?.IsVirtual == true,
            IsAbstract: accessor?.IsAbstract == true,
            IsOverride: IsOverride(accessor),
            GenericArity: 0, Token: TokenOf(property), ModuleMvid: MvidOf(property),
            Assembly: AssemblyNameOf(property),
            GetAccess: AccessOf(property.GetMethod), SetAccess: AccessOf(property.SetMethod));
    }

    private static AgentObjectMember DescribeMethod(MethodInfo method) => new(
        Kind: "method", Name: Truncate(method.Name),
        Access: Visibility(method.IsPublic, method.IsFamily, method.IsAssembly,
            method.IsFamilyOrAssembly, method.IsFamilyAndAssembly),
        DeclaringType: method.DeclaringType is { } declaring ? FormatType(declaring) : null,
        Type: FormatType(method.ReturnType),
        Parameters: method.GetParameters().Select(p => FormatType(p.ParameterType)).ToArray(),
        IndexParameters: null,
        IsStatic: method.IsStatic, IsVirtual: method.IsVirtual, IsAbstract: method.IsAbstract,
        IsOverride: IsOverride(method),
        GenericArity: method.IsGenericMethod ? method.GetGenericArguments().Length : 0,
        Token: TokenOf(method), ModuleMvid: MvidOf(method), Assembly: AssemblyNameOf(method));

    private static AgentObjectMember DescribeEvent(EventInfo @event)
    {
        var add = @event.AddMethod;
        return new AgentObjectMember(
            Kind: "event", Name: Truncate(@event.Name),
            Access: add is null ? "Private" : Visibility(add.IsPublic, add.IsFamily, add.IsAssembly,
                add.IsFamilyOrAssembly, add.IsFamilyAndAssembly),
            DeclaringType: @event.DeclaringType is { } declaring ? FormatType(declaring) : null,
            Type: @event.EventHandlerType is { } handler ? FormatType(handler) : null,
            Parameters: null, IndexParameters: null,
            IsStatic: add?.IsStatic == true,
            IsVirtual: add?.IsVirtual == true,
            IsAbstract: add?.IsAbstract == true,
            IsOverride: IsOverride(add),
            GenericArity: 0, Token: TokenOf(@event), ModuleMvid: MvidOf(@event),
            Assembly: AssemblyNameOf(@event));
    }

    private static string PropertyAccess(PropertyInfo property)
        => property.GetMethod?.IsPublic == true || property.SetMethod?.IsPublic == true ? "Public"
        : property.GetMethod?.IsFamily == true || property.SetMethod?.IsFamily == true ? "Protected"
        : property.GetMethod?.IsAssembly == true || property.SetMethod?.IsAssembly == true ? "Internal"
        : property.GetMethod?.IsFamilyOrAssembly == true || property.SetMethod?.IsFamilyOrAssembly == true
            ? "ProtectedInternal"
        : property.GetMethod?.IsFamilyAndAssembly == true || property.SetMethod?.IsFamilyAndAssembly == true
            ? "PrivateProtected"
        : "Private";

    private static string Visibility(bool isPublic, bool isFamily, bool isAssembly,
        bool isFamilyOrAssembly, bool isFamilyAndAssembly)
        => isPublic ? "Public"
        : isFamily ? "Protected"
        : isAssembly ? "Internal"
        : isFamilyOrAssembly ? "ProtectedInternal"
        : isFamilyAndAssembly ? "PrivateProtected"
        : "Private";

    private static bool IsOverride(MethodInfo? method)
    {
        if (method is not { IsVirtual: true }) return false;
        try
        {
            return !method.GetBaseDefinition().Equals(method);
        }
        catch (Exception ex) when (NotFatal(ex))
        {
            return false;
        }
    }

    private static string? TokenOf(MemberInfo member)
    {
        try
        {
            return $"0x{member.MetadataToken:X8}";
        }
        catch (Exception ex) when (NotFatal(ex))
        {
            return null;
        }
    }

    private static string? MvidOf(MemberInfo member)
    {
        try
        {
            return member.Module.ModuleVersionId.ToString("D");
        }
        catch (Exception ex) when (NotFatal(ex))
        {
            return null;
        }
    }

    /// <summary>成员所属模块的程序集全名（截断后）：跨程序集候选关联用，磁盘 PE 核验不在 Core 内。</summary>
    private static string? AssemblyNameOf(MemberInfo member)
    {
        try
        {
            return member.Module.Assembly.FullName is { } fullName ? Truncate(fullName) : null;
        }
        catch (Exception ex) when (NotFatal(ex))
        {
            return null;
        }
    }

    private static string? AccessOf(MethodInfo? accessor)
        => accessor is null
            ? null
            : Visibility(accessor.IsPublic, accessor.IsFamily, accessor.IsAssembly,
                accessor.IsFamilyOrAssembly, accessor.IsFamilyAndAssembly);

    private static string TypeAccess(Type type)
        => type.IsPublic || type.IsNestedPublic ? "Public"
        : type.IsNestedFamily ? "Protected"
        : type.IsNestedAssembly || type.IsNotPublic ? "Internal"
        : type.IsNestedFamORAssem ? "ProtectedInternal"
        : type.IsNestedFamANDAssem ? "PrivateProtected"
        : "Private";

    private static (AgentObjectTypeInfo Value, List<string>? TruncatedLists) BuildTypeInfo(Type type)
    {
        var truncated = new List<string>();
        var baseChain = new List<Type>();
        for (var baseType = type.BaseType; baseType is not null && baseType != typeof(object);
            baseType = baseType.BaseType)
        {
            baseChain.Add(baseType);
        }
        if (baseChain.Count > MaxMetadataListEntries) truncated.Add("基类链");
        var baseTypes = baseChain.Take(MaxMetadataListEntries).Select(FormatType).ToList();

        var allInterfaces = type.GetInterfaces();
        if (allInterfaces.Length > MaxMetadataListEntries) truncated.Add("接口");
        var interfaces = allInterfaces.Select(FormatType).OrderBy(x => x, StringComparer.Ordinal)
            .Take(MaxMetadataListEntries).ToArray();

        var genericArguments = type.IsGenericType ? type.GetGenericArguments() : Type.EmptyTypes;
        if (genericArguments.Length > MaxMetadataListEntries) truncated.Add("泛型参数");
        var arguments = genericArguments.Take(MaxMetadataListEntries).Select(FormatType).ToArray();

        return (new AgentObjectTypeInfo(
            Name: FormatType(type),
            Kind: type.IsInterface ? "interface" : type.IsEnum ? "enum" : type.IsValueType ? "struct"
                : typeof(Delegate).IsAssignableFrom(type) ? "delegate" : "class",
            Access: TypeAccess(type),
            BaseTypes: baseTypes,
            Interfaces: interfaces,
            IsGenericType: type.IsGenericType,
            GenericArguments: arguments),
            truncated.Count > 0 ? truncated : null);
    }

    private static (AgentObjectCapabilities Value, List<string>? TruncatedLists) BuildCapabilities(Type type)
    {
        var interfaces = type.GetInterfaces();
        var allProperties = type.GetProperties(PublicFlags)
            .Where(p => typeof(ICommand).IsAssignableFrom(p.PropertyType)).Select(p => Truncate(p.Name))
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var allFields = type.GetFields(PublicFlags)
            .Where(f => typeof(ICommand).IsAssignableFrom(f.FieldType)).Select(f => Truncate(f.Name))
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        List<string>? truncated = null;
        if (allProperties.Length > MaxMetadataListEntries || allFields.Length > MaxMetadataListEntries)
        {
            truncated = [];
            if (allProperties.Length > MaxMetadataListEntries) truncated.Add("命令属性");
            if (allFields.Length > MaxMetadataListEntries) truncated.Add("命令字段");
        }
        return (new AgentObjectCapabilities(
            NotifyPropertyChanged: type == typeof(INotifyPropertyChanged)
                || interfaces.Any(i => i == typeof(INotifyPropertyChanged)),
            NotifyCollectionChanged: type == typeof(System.Collections.Specialized.INotifyCollectionChanged)
                || interfaces.Any(i => i == typeof(System.Collections.Specialized.INotifyCollectionChanged)),
            IsCommand: typeof(ICommand).IsAssignableFrom(type),
            CommandProperties: allProperties.Take(MaxMetadataListEntries).ToArray(),
            CommandFields: allFields.Take(MaxMetadataListEntries).ToArray()),
            truncated);
    }

    private static AgentObjectModuleInfo DescribeModule(Module module, MemberInfo tokenSource)
    {
        string? mvid = null, path = null, token = null;
        try { mvid = module.ModuleVersionId.ToString("D"); }
        catch (Exception ex) when (NotFatal(ex)) { }
        try { path = module.FullyQualifiedName; }
        catch (Exception ex) when (NotFatal(ex)) { }
        try { token = $"0x{tokenSource.MetadataToken:X8}"; }
        catch (Exception ex) when (NotFatal(ex)) { }
        var assembly = module.Assembly;
        var loadContext = "Unknown";
        try { loadContext = AssemblyLoadContext.GetLoadContext(assembly)?.Name ?? "Default"; }
        catch (Exception ex) when (NotFatal(ex)) { }
        return new AgentObjectModuleInfo(
            Mvid: mvid, Path: string.IsNullOrEmpty(path) ? null : Truncate(path), Token: token,
            LoadContext: Truncate(loadContext),
            Assembly: assembly.FullName is { } fullName ? Truncate(fullName) : null,
            IsDynamic: assembly.IsDynamic, IsCollectible: assembly.IsCollectible);
    }

    private static string KindOf(MemberInfo member) => member switch
    {
        Type => "type",
        MethodInfo => "method",
        ConstructorInfo => "constructor",
        FieldInfo => "field",
        PropertyInfo => "property",
        EventInfo => "event",
        _ => "member",
    };

    private static string FormatType(Type type) => Truncate(FormatTypeCore(type));

    private static string FormatTypeCore(Type type)
    {
        if (type.IsByRef) return FormatType(type.GetElementType()!) + "&";
        if (type.IsPointer) return FormatType(type.GetElementType()!) + "*";
        if (type.IsArray)
            return FormatType(type.GetElementType()!) + $"[{new string(',', type.GetArrayRank() - 1)}]";
        if (type.IsGenericParameter) return type.Name;
        if (type.IsGenericType)
        {
            var name = type.Name;
            var tick = name.IndexOf('`');
            if (tick >= 0) name = name[..tick];
            var prefix = type.Namespace is { Length: > 0 } ns ? ns + "." : "";
            var arguments = string.Join(", ", type.GetGenericArguments().Select(FormatType));
            return $"{prefix}{name}<{arguments}>";
        }
        return type.FullName ?? type.Name;
    }

    /// <summary>单条元数据字符串上限：超出截断为 511 字符 + …（兼顾代理对边界）。</summary>
    private static string Truncate(string text)
        => text.Length <= MaxMetadataStringChars ? text
        : text[..(char.IsHighSurrogate(text[MaxMetadataStringChars - 1])
            ? MaxMetadataStringChars - 1 : MaxMetadataStringChars)] + "…";

    /// <summary>值的精确 UTF8 序列化字节数（含 JSON 转义），用于字节预算的逐项计量。</summary>
    private static int SizeOf<T>(T value)
        => Encoding.UTF8.GetByteCount(AgentJson.Serialize(value));

    private AgentObjectReadResult ReadPath(object root, string path, AgentObjectReadRequest request)
    {
        var outcome = AgentClrPathReader.ReadWithLeaf(root, path);
        var evidence = outcome.Evidence;
        if (evidence.State != "Read")
            return new AgentObjectReadResult(
                State: evidence.State, Mechanism: "Path", Value: new(evidence.Value),
                Items: null, Paging: null, SegmentIndex: evidence.SegmentIndex,
                Segment: evidence.Segment, Detail: evidence.Detail);
        var label = outcome.LeafLabel ?? path;
        var captured = _registry.Capture(outcome.Leaf, label);
        return ApplyPaging(new AgentObjectReadResult(
            State: "Read", Mechanism: "Path", Value: captured, Items: null, Paging: null),
            outcome.Leaf, label, request);
    }

    private AgentObjectReadResult ReadField(object root, string field, AgentObjectReadRequest request)
    {
        var type = root.GetType();
        var found = FindInstanceField(type, field);
        if (found is null)
        {
            var isStatic = type.GetField(field,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) is not null;
            return new AgentObjectReadResult(
                State: isStatic ? "NotInstanceField" : "FieldNotFound", Mechanism: "Field",
                Value: null, Items: null, Paging: null,
                Detail: isStatic
                    ? $"「{Truncate(field)}」是静态字段；只支持实例字段。"
                    : $"未找到实例字段「{Truncate(field)}」。");
        }
        object? fieldValue;
        try
        {
            fieldValue = found.GetValue(root);
        }
        catch (Exception ex) when (NotFatal(ex))
        {
            return new AgentObjectReadResult(State: "FieldReadFailed", Mechanism: "Field",
                Value: null, Items: null, Paging: null, Detail: ex.GetType().Name);
        }
        var captured = _registry.Capture(fieldValue, field);
        var notes = found.IsPublic
            ? null
            : new[] { $"字段「{Truncate(field)}」是非公开实例字段，按显式请求读取。" };
        return ApplyPaging(new AgentObjectReadResult(
            State: "Read", Mechanism: "Field", Value: captured, Items: null, Paging: null, Notes: notes),
            fieldValue, field, request);
    }

    private static FieldInfo? FindInstanceField(Type type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var field = current.GetField(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field is not null) return field;
        }
        return null;
    }

    private AgentObjectReadResult ApplyPaging(AgentObjectReadResult result, object? leaf, string label,
        AgentObjectReadRequest request)
    {
        if (request.Offset is not { } offset) return result;
        if (leaf is string || leaf is not IEnumerable)
            return result with { State = "PagingUnsupported", Detail = "结果不是序列，无法分页。" };
        var enumerable = (IEnumerable)leaf;
        var limit = request.Limit;
        int? total = null;
        if (leaf is ICollection collection)
        {
            try { total = collection.Count; }
            catch (Exception ex) when (NotFatal(ex)) { }
        }
        var candidates = new List<AgentObjectValue>();
        var scanHasMore = false;
        try
        {
            var enumerator = enumerable.GetEnumerator();
            try
            {
                var index = 0;
                while (enumerator.MoveNext())
                {
                    if (index++ < offset) continue;
                    if (candidates.Count >= limit)
                    {
                        scanHasMore = true;
                        break;
                    }
                    candidates.Add(_registry.Capture(enumerator.Current, label));
                }
            }
            finally
            {
                try { (enumerator as IDisposable)?.Dispose(); }
                catch (Exception ex) when (NotFatal(ex)) { }
            }
        }
        catch (Exception ex) when (NotFatal(ex))
        {
            return result with { State = "EnumerationFailed", Items = null, Paging = null, Detail = ex.GetType().Name };
        }

        var moreAfter = scanHasMore;
        var notes = result.Notes is { Count: > 0 } existing ? new List<string>(existing) : [];
        if (total is null) notes.Add(UnknownTotalNote);

        // 骨架按最大形态计量（空条目数组、分页最大占位、含跳过提示占位），
        // 最终结果每个部分都不大于骨架对应项，保证序列化 ≤ 预算。
        var skeleton = result with
        {
            Items = [],
            Paging = new AgentObjectPage(offset, limit, candidates.Count, total, false,
                offset + candidates.Count),
            Notes = offset + candidates.Count > MaxScanOffset
                ? [.. notes, OversizedFirstItemNote, ScanLimitNote]
                : [.. notes, OversizedFirstItemNote],
        };
        var remaining = _maxResultBytes - SizeOf(skeleton);
        var kept = new List<AgentObjectValue>(candidates.Count);
        foreach (var item in candidates)
        {
            var cost = SizeOf(item) + 1; // 数组内逗号分隔符
            if (cost > remaining) break;
            kept.Add(item);
            remaining -= cost;
        }

        int? nextOffset;
        var skipped = kept.Count == 0 && candidates.Count > 0;
        if (skipped)
        {
            nextOffset = candidates.Count > 1 || moreAfter ? offset + 1 : null;
            notes.Add(OversizedFirstItemNote);
        }
        else if (kept.Count < candidates.Count)
            nextOffset = offset + kept.Count;
        else
            nextOffset = moreAfter ? offset + candidates.Count : null;
        if (nextOffset > MaxScanOffset)
        {
            notes.Add(ScanLimitNote);
            nextOffset = null;
        }

        return result with
        {
            Items = kept,
            Paging = new AgentObjectPage(offset, limit, kept.Count, total,
                nextOffset is not null, nextOffset),
            Notes = notes.Count > 0 ? notes : null,
        };
    }

    private static string OutcomeState(AgentObjectReferenceOutcome outcome) => outcome switch
    {
        AgentObjectReferenceOutcome.CrossInstance => "CrossInstanceReference",
        AgentObjectReferenceOutcome.Expired => "ExpiredReference",
        _ => "InvalidReference",
    };

    private static AgentObjectReadResult ReadError(string state, string detail)
        => new(State: state, Mechanism: null, Value: null, Items: null, Paging: null, Detail: detail);

    private static AgentObjectInspectResult Error(AgentObjectInspectRequest request, string state, string detail)
        => new(State: state, Kind: Truncate(request.Kind), NodeId: request.NodeId,
            Self: null, Type: null, Module: null, Capabilities: null,
            Members: null, Paging: null, Notes: null, Detail: Truncate(detail));

    private static bool NotFatal(Exception ex) => ex is not (OutOfMemoryException or AccessViolationException);
}
