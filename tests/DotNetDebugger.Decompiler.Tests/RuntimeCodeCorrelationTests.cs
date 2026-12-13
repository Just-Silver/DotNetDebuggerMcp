using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DotNetDebugger.Decompiler.Metadata;
using Xunit;

namespace DotNetDebugger.Decompiler.Tests;

/// <summary>
/// 运行时↔磁盘 PE 关联核验（<see cref="RuntimeCodeCorrelation.Verify"/>）：同一 PEReader 先比对运行时 MVID 与磁盘 MVID，
/// 再解析 token 的实际种类与所属类型。状态口径：Verified=运行时 MVID 与磁盘一致（token 提供时也解析成功）；
/// Candidate=文件可读但未提供运行时 MVID（同一性未核验）；NoFile=路径缺失/文件不存在/不可读（动态模块无磁盘映像边界）；
/// Mismatch=磁盘 MVID ≠ 运行时声明（同名不同文件或文件已被替换）；NoDefinition=token 在该文件中不是可关联的类型/成员定义。
/// 优先级 NoFile &gt; Mismatch &gt; NoDefinition &gt; Verified/Candidate。
/// </summary>
public sealed class RuntimeCodeCorrelationTests
{
    private static string Dll => TestDataPaths.TestSamplesDll;

    private static string ExtDll =>
        Path.Combine(Path.GetDirectoryName(Dll)!, "DotNetDebuggerMcp.TestSamplesExt.dll");

    private static string Members => $"{TestDataPaths.SamplesNamespace}.Members";

    // ---- 正向：MVID 一致 + 定义 token 解析 ----

    [Fact]
    public void Verify_MVID一致且方法token_返回Verified与类型成员名()
    {
        var mvid = ReadDiskMvid(Dll);
        var token = FindMethodToken(Dll, Members, "Raise");

        var r = RuntimeCodeCorrelation.Verify(Dll, mvid, token);

        Assert.Equal(CorrelationStatus.Verified, r.Status);
        Assert.Equal("MethodDef", r.TokenKind);
        Assert.Equal(Members, r.TypeFullName);
        Assert.Equal("Raise", r.MemberName);
        Assert.Equal(mvid, r.DiskModuleVersionId);
        Assert.False(string.IsNullOrWhiteSpace(r.Message));
    }

    [Fact]
    public void Verify_类型token_返回TypeDef种类与类型全名且无成员名()
    {
        var mvid = ReadDiskMvid(Dll);
        var token = FindTypeToken(Dll, $"{TestDataPaths.SamplesNamespace}.Container+Inner");

        var r = RuntimeCodeCorrelation.Verify(Dll, mvid, token);

        Assert.Equal(CorrelationStatus.Verified, r.Status);
        Assert.Equal("TypeDef", r.TokenKind);
        Assert.Equal($"{TestDataPaths.SamplesNamespace}.Container+Inner", r.TypeFullName);
        Assert.Null(r.MemberName);
    }

    [Fact]
    public void Verify_访问器token_如实解析为方法名不被过滤()
    {
        var mvid = ReadDiskMvid(Dll);
        var token = FindMethodToken(Dll, Members, "get_Count");

        var r = RuntimeCodeCorrelation.Verify(Dll, mvid, token);

        Assert.Equal(CorrelationStatus.Verified, r.Status);
        Assert.Equal("MethodDef", r.TokenKind);
        Assert.Equal(Members, r.TypeFullName);
        Assert.Equal("get_Count", r.MemberName);
    }

    [Fact]
    public void Verify_嵌套类型方法token_类型全名以加号连接()
    {
        var mvid = ReadDiskMvid(Dll);
        var token = FindMethodToken(Dll, $"{TestDataPaths.SamplesNamespace}.Container+Inner", "Hi");

        var r = RuntimeCodeCorrelation.Verify(Dll, mvid, token);

        Assert.Equal(CorrelationStatus.Verified, r.Status);
        Assert.Equal($"{TestDataPaths.SamplesNamespace}.Container+Inner", r.TypeFullName);
        Assert.Equal("Hi", r.MemberName);
    }

    [Fact]
    public void Verify_泛型类型方法token_类型全名带arity()
    {
        var mvid = ReadDiskMvid(Dll);
        var token = FindMethodToken(Dll, $"{TestDataPaths.SamplesNamespace}.GenericBox`1", "Add");

        var r = RuntimeCodeCorrelation.Verify(Dll, mvid, token);

        Assert.Equal(CorrelationStatus.Verified, r.Status);
        Assert.Equal($"{TestDataPaths.SamplesNamespace}.GenericBox`1", r.TypeFullName);
        Assert.Equal("Add", r.MemberName);
    }

    [Fact]
    public void Verify_编译器生成状态机token_照常解析不被过滤()
    {
        // 关联层报告事实：状态机 MoveNext 是文件里的真实定义，过滤（如有）是展示层职责
        var mvid = ReadDiskMvid(Dll);
        var token = FindStateMachineMoveNextToken(Dll);

        var r = RuntimeCodeCorrelation.Verify(Dll, mvid, token);

        Assert.Equal(CorrelationStatus.Verified, r.Status);
        Assert.Equal("MethodDef", r.TokenKind);
        Assert.NotNull(r.TypeFullName);
        Assert.Contains("<Go>d__", r.TypeFullName);
        Assert.Equal("MoveNext", r.MemberName);
    }

    [Fact]
    public void Verify_字段属性事件token_种类与成员名如实解析()
    {
        var mvid = ReadDiskMvid(Dll);

        var field = RuntimeCodeCorrelation.Verify(Dll, mvid, FindFieldToken(Dll, Members, "Name"));
        Assert.Equal(CorrelationStatus.Verified, field.Status);
        Assert.Equal("Field", field.TokenKind);
        Assert.Equal(Members, field.TypeFullName);
        Assert.Equal("Name", field.MemberName);

        var prop = RuntimeCodeCorrelation.Verify(Dll, mvid, FindPropertyToken(Dll, Members, "Count"));
        Assert.Equal(CorrelationStatus.Verified, prop.Status);
        Assert.Equal("Property", prop.TokenKind);
        Assert.Equal(Members, prop.TypeFullName);
        Assert.Equal("Count", prop.MemberName);

        var evt = RuntimeCodeCorrelation.Verify(Dll, mvid, FindEventToken(Dll, Members, "Changed"));
        Assert.Equal(CorrelationStatus.Verified, evt.Status);
        Assert.Equal("Event", evt.TokenKind);
        Assert.Equal(Members, evt.TypeFullName);
        Assert.Equal("Changed", evt.MemberName);
    }

    // ---- MVID 声明缺位 / token 缺位 ----

    [Fact]
    public void Verify_未提供运行时MVID_token照常解析但状态为Candidate()
    {
        var token = FindMethodToken(Dll, Members, "Raise");

        var r = RuntimeCodeCorrelation.Verify(Dll, null, token);

        Assert.Equal(CorrelationStatus.Candidate, r.Status);
        Assert.Equal("MethodDef", r.TokenKind);
        Assert.Equal(Members, r.TypeFullName);
        Assert.Equal("Raise", r.MemberName);
        Assert.Equal(ReadDiskMvid(Dll), r.DiskModuleVersionId);
    }

    [Fact]
    public void Verify_未提供MVID与token_返回Candidate只有文件事实()
    {
        var r = RuntimeCodeCorrelation.Verify(Dll, null, null);

        Assert.Equal(CorrelationStatus.Candidate, r.Status);
        Assert.Null(r.TokenKind);
        Assert.Null(r.TypeFullName);
        Assert.Null(r.MemberName);
        Assert.Equal(ReadDiskMvid(Dll), r.DiskModuleVersionId);
    }

    [Fact]
    public void Verify_MVID一致未提供token_返回Verified()
    {
        var mvid = ReadDiskMvid(Dll);

        var r = RuntimeCodeCorrelation.Verify(Dll, mvid, null);

        Assert.Equal(CorrelationStatus.Verified, r.Status);
        Assert.Null(r.TokenKind);
        Assert.Null(r.TypeFullName);
        Assert.Null(r.MemberName);
        Assert.Equal(mvid, r.DiskModuleVersionId);
    }

    // ---- 同名不同文件 / MVID 不一致 ----

    [Fact]
    public void Verify_同名不同文件MVID不符_返回Mismatch且不解析token()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "correlation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 同名不同内容：Ext 程序集拷成 TestSamples 的文件名——磁盘文件与运行时模块不是同一份
            var sameNamePath = Path.Combine(tempDir, Path.GetFileName(Dll));
            File.Copy(ExtDll, sameNamePath);

            var runtimeMvid = ReadDiskMvid(Dll);
            var methodToken = FindMethodToken(Dll, Members, "Raise");

            var r = RuntimeCodeCorrelation.Verify(sameNamePath, runtimeMvid, methodToken);

            Assert.Equal(CorrelationStatus.Mismatch, r.Status);
            Assert.Equal(ReadDiskMvid(ExtDll), r.DiskModuleVersionId);
            Assert.Null(r.TypeFullName);
            Assert.Null(r.MemberName);
            Assert.Contains("不一致", r.Message);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // ---- NoDefinition：token 不是本模块可关联定义 ----

    [Fact]
    public void Verify_非定义表token_返回NoDefinition并报告实际种类()
    {
        var mvid = ReadDiskMvid(Dll);
        var memberRef = FindMemberRefToken(Dll);

        var r = RuntimeCodeCorrelation.Verify(Dll, mvid, memberRef);

        Assert.Equal(CorrelationStatus.NoDefinition, r.Status);
        Assert.Equal("MemberRef", r.TokenKind);
        Assert.Null(r.TypeFullName);
        Assert.Null(r.MemberName);
        Assert.Equal(mvid, r.DiskModuleVersionId);
    }

    [Fact]
    public void Verify_行号无效的定义token_返回NoDefinition并报告种类()
    {
        var mvid = ReadDiskMvid(Dll);
        var methodToken = FindMethodToken(Dll, Members, "Raise");
        var tableByte = methodToken & unchecked((int)0xFF000000);

        var rowZero = RuntimeCodeCorrelation.Verify(Dll, mvid, tableByte | 0);
        Assert.Equal(CorrelationStatus.NoDefinition, rowZero.Status);
        Assert.Equal("MethodDef", rowZero.TokenKind);

        var rowTooBig = RuntimeCodeCorrelation.Verify(Dll, mvid, tableByte | 0x00FFFFF0);
        Assert.Equal(CorrelationStatus.NoDefinition, rowTooBig.Status);
        Assert.Equal("MethodDef", rowTooBig.TokenKind);
    }

    // ---- NoFile：路径缺失 / 文件不存在 / 读取失败（动态边界 + 异常消息安全） ----

    [Fact]
    public void Verify_路径缺失_返回NoFile并提示动态模块边界()
    {
        var mvid = ReadDiskMvid(Dll);
        var token = FindMethodToken(Dll, Members, "Raise");

        var nullPath = RuntimeCodeCorrelation.Verify(null, mvid, token);
        Assert.Equal(CorrelationStatus.NoFile, nullPath.Status);
        Assert.Null(nullPath.DiskModuleVersionId);
        Assert.Contains("路径缺失", nullPath.Message);
        Assert.Contains("动态", nullPath.Message);

        var emptyPath = RuntimeCodeCorrelation.Verify("", mvid, token);
        Assert.Equal(CorrelationStatus.NoFile, emptyPath.Status);
        Assert.Contains("路径缺失", emptyPath.Message);
    }

    [Fact]
    public void Verify_文件不存在_返回NoFile并提示动态边界()
    {
        var mvid = ReadDiskMvid(Dll);
        var token = FindMethodToken(Dll, Members, "Raise");
        var missing = Path.Combine(Path.GetTempPath(), "no-such-module-" + Guid.NewGuid().ToString("N") + ".dll");

        var r = RuntimeCodeCorrelation.Verify(missing, mvid, token);

        Assert.Equal(CorrelationStatus.NoFile, r.Status);
        Assert.Null(r.DiskModuleVersionId);
        Assert.Contains("不存在", r.Message);
        Assert.Contains("动态", r.Message);
    }

    [Fact]
    public void Verify_读取失败_返回NoFile且消息为受控中文不含异常细节()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "correlation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 非托管 PE（文本文件）：PEReader 打开抛 BadImageFormatException → 受控中文，不泄英文异常
            var textPath = Path.Combine(tempDir, "NotManaged.dll");
            File.WriteAllText(textPath, "这不是 PE 映像");
            var textResult = RuntimeCodeCorrelation.Verify(textPath, null, null);
            Assert.Equal(CorrelationStatus.NoFile, textResult.Status);
            Assert.Null(textResult.DiskModuleVersionId);
            Assert.Contains("不可读", textResult.Message);
            Assert.DoesNotContain("Exception", textResult.Message);
            Assert.DoesNotContain("BadImageFormat", textResult.Message);

            // 目录当路径（Windows 下 FileStream 抛 UnauthorizedAccessException）→ 同样受控
            var dirResult = RuntimeCodeCorrelation.Verify(tempDir, null, null);
            Assert.Equal(CorrelationStatus.NoFile, dirResult.Status);
            Assert.DoesNotContain("Exception", dirResult.Message);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Verify_原生PE无CLR元数据_返回NoFile且不抛异常()
    {
        // kernel32.dll 是本机有效的原生 PE，但不含 CLR metadata（PEReader.HasMetadata=false）：
        // 关联核验必须把「不是托管 PE 映像」收敛为受控 NoFile，而不是让 GetMetadataReader 的异常穿出。
        var nativePath = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        if (!File.Exists(nativePath)) Assert.Skip("本机缺少 kernel32.dll 原生 PE 夹具。");

        using (var fs = File.OpenRead(nativePath))
        using (var pe = new PEReader(fs))
        {
            Assert.False(pe.HasMetadata); // 夹具前提：有效 PE、无 CLR metadata
        }

        var r = RuntimeCodeCorrelation.Verify(nativePath, Guid.NewGuid(), 0x06000001);

        Assert.Equal(CorrelationStatus.NoFile, r.Status);
        Assert.Null(r.DiskModuleVersionId);
        Assert.Equal("MethodDef", r.TokenKind); // 纯位解码，不依赖文件读取
        Assert.Null(r.TypeFullName);
        Assert.Null(r.MemberName);
        Assert.Contains("托管 PE", r.Message);
        Assert.DoesNotContain("Exception", r.Message);
    }

    // ---- UNC/设备路径：默认核验不做隐式 IO ----

    [Fact]
    public void Verify_UNC或设备路径_默认不隐式IO_返回候选且不读磁盘()
    {
        var mvid = ReadDiskMvid(Dll);
        var token = FindMethodToken(Dll, Members, "Raise");

        // 若实现尝试读 UNC，不可达网络路径会抛 IOException → NoFile，候选断言即失败（证明未做隐式 IO）
        var unc = RuntimeCodeCorrelation.Verify(@"\\nonexistent-server\share\SomeModule.dll", mvid, token);
        Assert.Equal(CorrelationStatus.Candidate, unc.Status);
        Assert.Null(unc.DiskModuleVersionId);
        Assert.Equal("MethodDef", unc.TokenKind); // 纯位解码，不依赖文件读取
        Assert.Null(unc.TypeFullName);
        Assert.Null(unc.MemberName);
        Assert.Contains("IO", unc.Message);

        var device = RuntimeCodeCorrelation.Verify(@"\\.\SomeDevice", null, null);
        Assert.Equal(CorrelationStatus.Candidate, device.Status);
        Assert.Null(device.DiskModuleVersionId);
    }

    // ---- 状态优先级 ----

    [Fact]
    public void Verify_状态优先级_NoFile先于Mismatch_且NoDefinition先于Candidate()
    {
        var wrongMvid = Guid.NewGuid();
        var memberRef = FindMemberRefToken(Dll);

        // NoFile 优先：路径缺失时即使带了 MVID/token 声明也无从核验
        var noFile = RuntimeCodeCorrelation.Verify(null, wrongMvid, memberRef);
        Assert.Equal(CorrelationStatus.NoFile, noFile.Status);

        // Mismatch 优先：磁盘是另一份文件时不再解析 token（即使 token 声明本身也无效）
        var mismatch = RuntimeCodeCorrelation.Verify(Dll, wrongMvid, memberRef);
        Assert.Equal(CorrelationStatus.Mismatch, mismatch.Status);
        Assert.Null(mismatch.TypeFullName);

        // NoDefinition 优先于 Candidate：token 声明失败时不能停在「候选」
        var noDefinition = RuntimeCodeCorrelation.Verify(Dll, null, memberRef);
        Assert.Equal(CorrelationStatus.NoDefinition, noDefinition.Status);
    }

    // ---- 文件句柄不残留（结果只反映调用瞬间，调用后文件可被替换/独占） ----

    [Fact]
    public void Verify_返回后不持有文件句柄_可独占打开同一文件()
    {
        // 用临时副本隔离：套件并行时其它测试类也在读 TestSamples.dll，独占打开共享主文件会与并行读竞争
        var tempDir = Path.Combine(Path.GetTempPath(), "correlation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var tempDll = Path.Combine(tempDir, Path.GetFileName(Dll));
            File.Copy(Dll, tempDll);

            var mvid = ReadDiskMvid(tempDll);
            var r = RuntimeCodeCorrelation.Verify(tempDll, mvid, FindMethodToken(tempDll, Members, "Raise"));
            Assert.Equal(CorrelationStatus.Verified, r.Status);

            using var exclusively = new FileStream(tempDll, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.True(exclusively.CanRead);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // ---- 测试辅助：元数据读取（token 动态解析，避免与 TestData 漂移） ----

    private static Guid ReadDiskMvid(string path)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        return reader.GetGuid(reader.GetModuleDefinition().Mvid);
    }

    private static int FindTypeToken(string path, string typeFullName)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        foreach (var th in reader.TypeDefinitions)
            if (MetadataNaming.FullName(reader, reader.GetTypeDefinition(th)) == typeFullName)
                return MetadataTokens.GetToken(th);
        throw new InvalidOperationException($"未找到类型 {typeFullName}");
    }

    private static int FindMethodToken(string path, string typeFullName, string methodName)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        foreach (var th in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(th);
            if (MetadataNaming.FullName(reader, td) != typeFullName) continue;
            foreach (var mh in td.GetMethods())
                if (reader.GetString(reader.GetMethodDefinition(mh).Name) == methodName)
                    return MetadataTokens.GetToken(mh);
        }
        throw new InvalidOperationException($"未找到方法 {typeFullName}::{methodName}");
    }

    private static int FindFieldToken(string path, string typeFullName, string fieldName)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        foreach (var th in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(th);
            if (MetadataNaming.FullName(reader, td) != typeFullName) continue;
            foreach (var fh in td.GetFields())
                if (reader.GetString(reader.GetFieldDefinition(fh).Name) == fieldName)
                    return MetadataTokens.GetToken(fh);
        }
        throw new InvalidOperationException($"未找到字段 {typeFullName}::{fieldName}");
    }

    private static int FindPropertyToken(string path, string typeFullName, string propertyName)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        foreach (var th in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(th);
            if (MetadataNaming.FullName(reader, td) != typeFullName) continue;
            foreach (var ph in td.GetProperties())
                if (reader.GetString(reader.GetPropertyDefinition(ph).Name) == propertyName)
                    return MetadataTokens.GetToken(ph);
        }
        throw new InvalidOperationException($"未找到属性 {typeFullName}::{propertyName}");
    }

    private static int FindEventToken(string path, string typeFullName, string eventName)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        foreach (var th in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(th);
            if (MetadataNaming.FullName(reader, td) != typeFullName) continue;
            foreach (var eh in td.GetEvents())
                if (reader.GetString(reader.GetEventDefinition(eh).Name) == eventName)
                    return MetadataTokens.GetToken(eh);
        }
        throw new InvalidOperationException($"未找到事件 {typeFullName}::{eventName}");
    }

    private static int FindMemberRefToken(string path)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        foreach (var h in reader.MemberReferences)
            return MetadataTokens.GetToken(h);
        throw new InvalidOperationException("TestSamples 无 MemberRef");
    }

    private static int FindStateMachineMoveNextToken(string path)
    {
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        foreach (var th in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(th);
            if (!reader.GetString(td.Name).StartsWith("<Go>d__", StringComparison.Ordinal)) continue;
            foreach (var mh in td.GetMethods())
                if (reader.GetString(reader.GetMethodDefinition(mh).Name) == "MoveNext")
                    return MetadataTokens.GetToken(mh);
        }
        throw new InvalidOperationException("TestSamples 未找到 <Go>d__ 状态机 MoveNext");
    }
}
