using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace DotNetDebugger.Decompiler.Metadata;

/// <summary>运行时↔磁盘关联核验状态（优先级 NoFile &gt; Mismatch &gt; NoDefinition &gt; Verified/Candidate）。</summary>
public enum CorrelationStatus
{
    /// <summary>提供的运行时 MVID 与磁盘一致（token 若提供也解析成功）。</summary>
    Verified,

    /// <summary>同一性未核验：未提供运行时 MVID，或路径为 UNC/设备命名空间未读取文件。</summary>
    Candidate,

    /// <summary>路径缺失、文件不存在、不可读或不是带 CLR 元数据的托管 PE（动态/内存模块无磁盘映像属此边界）。</summary>
    NoFile,

    /// <summary>磁盘 MVID ≠ 运行时声明（同名不同文件或文件已被替换）。</summary>
    Mismatch,

    /// <summary>token 在该文件中不是可关联的类型/成员定义（表种类不符或行号无效）。</summary>
    NoDefinition,
}

/// <summary>
/// 关联核验结果。<c>TokenKind</c> 为 token 表种类（纯位解码、无 IO；token 未提供为 null）；
/// <c>TypeFullName</c>/<c>MemberName</c> 仅在读取磁盘并解析成功时非 null（TypeDef token 的 MemberName 恒 null）；
/// <c>DiskModuleVersionId</c> 为磁盘侧实际读到的 MVID（未读取文件为 null）；
/// <c>Message</c> 为受控中文说明——不透出原始异常内容，路径按调用方原样回显（不做解析/展开）。
/// </summary>
public sealed record CorrelationResult(
    CorrelationStatus Status,
    string? TokenKind,
    string? TypeFullName,
    string? MemberName,
    Guid? DiskModuleVersionId,
    string Message);

/// <summary>
/// 运行时模块/成员与磁盘 PE 的关联核验（宿主在把运行时类型/成员关联到磁盘反编译结果前调用）：
/// 同一 PEReader 先比对运行时声明的 MVID 与磁盘 MVID（模块同一性），再解析声明 token 的实际种类与所属类型。
/// </summary>
public static class RuntimeCodeCorrelation
{
    /// <summary>
    /// 核验 <paramref name="moduleVersionId"/>/<paramref name="token"/> 声明与 <paramref name="path"/> 磁盘文件的关联。
    /// 结果只反映调用瞬间读到的磁盘内容——<b>不承诺调用返回后文件未被替换</b>，不缓存、不持有文件句柄；
    /// 需要持续保证时由调用方在使用点重新调用。UNC（\\server\...）与设备命名空间（\\?\、\\.\）路径
    /// 默认不做隐式网络/设备 IO，直接返回候选（未核验）。非托管/原生 PE（无 CLR metadata）按无磁盘关联映像
    /// 返回 NoFile；任何读取失败均转受控中文说明，不抛异常。
    /// </summary>
    /// <param name="path">模块磁盘映像路径（null/空白 = 路径缺失，动态/内存模块无磁盘映像）。</param>
    /// <param name="moduleVersionId">运行时模块 MVID 声明（null = 未提供，同一性不核验）。</param>
    /// <param name="token">定义 token 声明（null = 未提供；0/越界行/非定义表按 NoDefinition）。</param>
    /// <returns>核验结果（永不抛异常）。</returns>
    public static CorrelationResult Verify(string? path, Guid? moduleVersionId, int? token)
    {
        var kind = token is { } t ? DescribeTable((uint)t >> 24) : null;

        if (string.IsNullOrWhiteSpace(path))
            return new(CorrelationStatus.NoFile, kind, null, null, null,
                "未提供模块路径（路径缺失；动态/内存模块无磁盘映像，无法核验）。");

        if (IsNetworkOrDevicePath(path))
            return new(CorrelationStatus.Candidate, kind, null, null, null,
                "路径属 UNC/设备命名空间，默认核验不做隐式网络/设备 IO，未读取文件（候选，未核验）。");

        try
        {
            return VerifyLocalFile(path, moduleVersionId, token, kind);
        }
        catch (FileNotFoundException)
        {
            return new(CorrelationStatus.NoFile, kind, null, null, null,
                $"模块文件不存在：{path}（动态/内存模块可能无磁盘映像）。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or BadImageFormatException or ArgumentException or NotSupportedException)
        {
            return new(CorrelationStatus.NoFile, kind, null, null, null,
                $"模块文件不可读或不是托管 PE 映像：{path}。");
        }
    }

    /// <summary>本地文件核验：打开 → 读磁盘 MVID → 比对 → 解析 token（调用方保证已排除 UNC/设备路径并兜住异常）。</summary>
    private static CorrelationResult VerifyLocalFile(string path, Guid? moduleVersionId, int? token, string? kind)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var pe = new PEReader(fs);
        if (!pe.HasMetadata)
            return new(CorrelationStatus.NoFile, kind, null, null, null,
                $"模块文件不是带 CLR 元数据的托管 PE 映像（原生/非托管），无法关联运行时 token：{path}。");

        var reader = pe.GetMetadataReader();
        var diskMvid = reader.GetGuid(reader.GetModuleDefinition().Mvid);

        if (moduleVersionId is { } claimed && claimed != diskMvid)
            return new(CorrelationStatus.Mismatch, kind, null, null, diskMvid,
                $"磁盘 MVID {diskMvid} 与运行时 MVID {claimed} 不一致（同名不同文件或文件已被替换），未解析 token。");

        if (token is not int t)
            return moduleVersionId is null
                ? new(CorrelationStatus.Candidate, null, null, null, diskMvid,
                    "文件可读，但未提供运行时 MVID，模块同一性未核验。")
                : new(CorrelationStatus.Verified, null, null, null, diskMvid,
                    "磁盘 MVID 与运行时一致（未提供 token）。");

        var table = (uint)t >> 24;
        if (!IsDefinitionTable(table))
            return new(CorrelationStatus.NoDefinition, kind, null, null, diskMvid,
                $"token 种类 {kind} 不是本模块的类型/成员定义，无法关联。");

        var row = t & 0x00FFFFFF;
        var rowCount = table switch
        {
            0x02 => reader.TypeDefinitions.Count,
            0x04 => reader.FieldDefinitions.Count,
            0x06 => reader.MethodDefinitions.Count,
            0x14 => reader.EventDefinitions.Count,
            0x17 => reader.PropertyDefinitions.Count,
            _ => 0,
        };
        if (row < 1 || row > rowCount)
            return new(CorrelationStatus.NoDefinition, kind, null, null, diskMvid,
                $"token 行号 {row} 无效（{kind} 表行数 {rowCount}），无法关联。");

        var (typeFullName, memberName) = ResolveDefinition(reader, t);
        return moduleVersionId is null
            ? new(CorrelationStatus.Candidate, kind, typeFullName, memberName, diskMvid,
                "未提供运行时 MVID，模块同一性未核验；token 已在该文件解析。")
            : new(CorrelationStatus.Verified, kind, typeFullName, memberName, diskMvid,
                "磁盘 MVID 与运行时一致；token 解析为本模块定义。");
    }

    /// <summary>解析定义表 token → 所属类型全名 + 成员名（TypeDef 的 MemberName 为 null；表种类已由调用方校验）。</summary>
    private static (string? TypeFullName, string? MemberName) ResolveDefinition(MetadataReader reader, int token)
    {
        var row = token & 0x00FFFFFF;
        switch ((uint)token >> 24)
        {
            case 0x02:
            {
                var td = reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(row));
                return (MetadataNaming.FullName(reader, td), null);
            }
            case 0x06:
            {
                var md = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row));
                return (DeclaringTypeFullName(reader, md.GetDeclaringType()), reader.GetString(md.Name));
            }
            case 0x04:
            {
                var fd = reader.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(row));
                return (DeclaringTypeFullName(reader, fd.GetDeclaringType()), reader.GetString(fd.Name));
            }
            case 0x17:
            {
                var pd = reader.GetPropertyDefinition(MetadataTokens.PropertyDefinitionHandle(row));
                return (DeclaringTypeFullName(reader, pd.GetDeclaringType()), reader.GetString(pd.Name));
            }
            case 0x14:
            {
                var ed = reader.GetEventDefinition(MetadataTokens.EventDefinitionHandle(row));
                return (DeclaringTypeFullName(reader, ed.GetDeclaringType()), reader.GetString(ed.Name));
            }
            default:
                return (null, null);
        }
    }

    /// <summary>声明类型全名（nil 句柄防御性返回 null，正常元数据不出现）。</summary>
    private static string? DeclaringTypeFullName(MetadataReader reader, TypeDefinitionHandle handle)
        => handle.IsNil ? null : MetadataNaming.FullName(reader, reader.GetTypeDefinition(handle));

    /// <summary>可关联的定义表：TypeDef/Field/MethodDef/Event/Property（其余表一律 NoDefinition）。</summary>
    private static bool IsDefinitionTable(uint table) => table is 0x02 or 0x04 or 0x06 or 0x14 or 0x17;

    /// <summary>UNC（\\server\...）与设备命名空间（\\?\、\\.\ 等）：默认核验不做隐式网络/设备 IO。</summary>
    private static bool IsNetworkOrDevicePath(string path)
        => path.StartsWith("\\\\", StringComparison.Ordinal)
        || path.StartsWith("//", StringComparison.Ordinal);

    /// <summary>token 表种类名（ECMA-335 表名；未收录表回退十六进制表号）。</summary>
    private static string DescribeTable(uint table) => table switch
    {
        0x00 => "Module",
        0x01 => "TypeRef",
        0x02 => "TypeDef",
        0x04 => "Field",
        0x06 => "MethodDef",
        0x08 => "Param",
        0x09 => "InterfaceImpl",
        0x0A => "MemberRef",
        0x0B => "Constant",
        0x0C => "CustomAttribute",
        0x11 => "StandAloneSig",
        0x12 => "EventMap",
        0x14 => "Event",
        0x15 => "PropertyMap",
        0x17 => "Property",
        0x18 => "MethodSemantics",
        0x19 => "MethodImpl",
        0x1A => "ModuleRef",
        0x1B => "TypeSpec",
        0x1C => "ImplMap",
        0x20 => "Assembly",
        0x23 => "AssemblyRef",
        0x27 => "ExportedType",
        0x28 => "ManifestResource",
        0x2A => "GenericParam",
        0x2B => "MethodSpec",
        0x2C => "GenericParamConstraint",
        _ => $"0x{table:x2}",
    };
}
