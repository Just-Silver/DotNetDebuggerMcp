namespace SharpSight.Agent.Core;

/// <summary>
/// 分页窗口：Offset/Limit 为请求值，Returned/Total/HasMore 为实际结果。
/// NextOffset 精确语义：非 null ⟺ HasMore 为 true；正常续页为 Offset+Returned；
/// 字节预算截断同样给 Offset+Returned（真实首未交付索引，不是 Offset+Limit）；
/// 首项超预算被跳过且还有项目时为 Offset+1（Notes 说明）；末页或超出集合扫描上限时为 null。
/// Total 始终是真实全量（Read 序列无计数时为 null）。
/// </summary>
public sealed record AgentObjectPage(int Offset, int Limit, int Returned, int? Total, bool HasMore,
    int? NextOffset = null);

/// <summary>
/// 单个公开成员的声明形状元数据；只来自反射，不读取任何值。
/// Token 与 ModuleMvid+Assembly 成对才是可靠成员定位（继承成员可能来自其他程序集/模块，不与根对象 Module 配对）；
/// 程序集为真实 member.Module.Assembly.FullName（截断后），供跨程序集候选关联——
/// 磁盘 PE 核验只由宿主对根类型/命令身份完成，普通成员按候选对待。
/// GetAccess/SetAccess 仅属性有意义，null 表示对应访问器不存在。
/// </summary>
public sealed record AgentObjectMember(
    string Kind, string Name, string Access, string? DeclaringType, string? Type,
    IReadOnlyList<string>? Parameters, IReadOnlyList<string>? IndexParameters,
    bool IsStatic, bool IsVirtual, bool IsAbstract, bool IsOverride,
    int GenericArity, string? Token, string? ModuleMvid, string? Assembly = null,
    string? GetAccess = null, string? SetAccess = null);

/// <summary>类型形状元数据：名称、类种、访问级别、基类链、接口、泛型参数。</summary>
public sealed record AgentObjectTypeInfo(
    string Name, string Kind, string Access,
    IReadOnlyList<string> BaseTypes, IReadOnlyList<string> Interfaces,
    bool IsGenericType, IReadOnlyList<string> GenericArguments);

/// <summary>模块定位信息：MVID、模块路径、定义 token 与加载上下文（真实运行时身份，不做磁盘 PE 核验）。</summary>
public sealed record AgentObjectModuleInfo(
    string? Mvid, string? Path, string? Token, string LoadContext,
    string? Assembly, bool IsDynamic, bool IsCollectible);

/// <summary>通知与命令能力：只表示声明形态（接口实现、ICommand 形状的属性/字段），不执行任何取值。</summary>
public sealed record AgentObjectCapabilities(
    bool NotifyPropertyChanged, bool NotifyCollectionChanged, bool IsCommand,
    IReadOnlyList<string> CommandProperties, IReadOnlyList<string> CommandFields);

/// <summary>对象检查结果：State 为 Inspected/错误状态，Detail 为中文原因。</summary>
public sealed record AgentObjectInspectResult(
    string State, string Kind, int? NodeId, AgentObjectValue? Self,
    AgentObjectTypeInfo? Type, AgentObjectModuleInfo? Module,
    AgentObjectCapabilities? Capabilities, IReadOnlyList<AgentObjectMember>? Members,
    AgentObjectPage? Paging, IReadOnlyList<string>? Notes, string? Detail = null);

/// <summary>主动读取结果：Mechanism 为 Path/Field 执行机制证据，Paging 为受控分页窗口。</summary>
public sealed record AgentObjectReadResult(
    string State, string? Mechanism, AgentObjectValue? Value,
    IReadOnlyList<AgentObjectValue>? Items, AgentObjectPage? Paging,
    int? SegmentIndex = null, string? Segment = null,
    IReadOnlyList<string>? Notes = null, string? Detail = null);

/// <summary>
/// 成员的真实运行时代码身份（MVID、模块路径、定义 token、加载上下文），用于把
/// <c>ICommand.GetInterfaceMap</c> 实现方法等关联到 CLR 定位；磁盘 PE 同一性核验由 Decompiler 侧另行完成。
/// </summary>
public sealed record AgentCodeIdentity(
    string Kind, string Name, string? DeclaringType,
    string? Mvid, string? Path, string? Token,
    string LoadContext, string? Assembly);
