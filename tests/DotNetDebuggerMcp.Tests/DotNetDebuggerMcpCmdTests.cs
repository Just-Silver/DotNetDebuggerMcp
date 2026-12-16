using DotNetDebuggerMcp;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// CLI 入口测试：版本号与 -cg/-cc/-tk 分发。分发改用 AppServices 集合串行化（-cc 走 call_sequence 进程内反编译，
/// 触碰 AppServices 静态状态）；命令行分发复用对应工具（已在工具层测试覆盖），端到端 CLI 行为由 dotnet run 手工验证。
/// </summary>
[Collection("AppServices")]
public class DotNetDebuggerMcpCmdTests
{
    [Fact]
    public void Version_返回工具名加三位版本号()
    {
        var cmd = new DotNetDebuggerMcpCmd();
        Assert.StartsWith("DotNetDebuggerMcp ", cmd.Version);
        Assert.Matches(@"^DotNetDebuggerMcp \d+\.\d+\.\d+$", cmd.Version);
    }

    [Fact]
    public async Task DispatchCliAsync_cg加tk_输出方法级调用点()
    {
        // -cg -tk 分发走 call_edges 的 token 分支（纯元数据，不触碰 AppServices），应输出 Caller:: 调用点行
        var token = TestDataPaths.FirstCalleeMethodToken(TestDataPaths.TestSamplesDll);
        var result = await DotNetDebuggerMcpCmd.DispatchCliAsync(
            assembly: TestDataPaths.TestSamplesDll, typeName: "", memberName: "", entityTypes: "", nameContains: "", namespaceContains: "",
            searchString: "", fieldName: "",
            outputDir: "", project: false, nestedDirectories: false, signatures: false, hierarchy: false,
            dependencies: false, callGraph: true, callChain: false, fieldAccess: false, external: false, indirect: false, assemblyInfo: false,
            interfaceUsage: false, genericInstantiations: false,
            token: token, typeToken: "", lines: "", timeoutSeconds: 30, check: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains($"{TestDataPaths.SamplesNamespace}.Caller::", result);
    }

    [Fact]
    public async Task DispatchCliAsync_cc_输出调用序列与反编译()
    {
        // -cc -tk 分发走 call_sequence 的 token 分支（进程内反编译，串行化使用 AppServices）
        var token = ChainTopRunToken();
        var result = await DotNetDebuggerMcpCmd.DispatchCliAsync(
            assembly: TestDataPaths.TestSamplesDll, typeName: "", memberName: "", entityTypes: "", nameContains: "", namespaceContains: "",
            searchString: "", fieldName: "",
            outputDir: "", project: false, nestedDirectories: false, signatures: false, hierarchy: false,
            dependencies: false, callGraph: false, callChain: true, fieldAccess: false, external: false, indirect: false, assemblyInfo: false,
            interfaceUsage: false, genericInstantiations: false,
            token: token, typeToken: "", lines: "", timeoutSeconds: 30, check: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("方法体调用序列:", result);
        Assert.Contains("ChainMid::", result);
    }

    [Fact]
    public async Task DispatchCliAsync_iu_输出接口实现者与调用点()
    {
        // -iu 分发走 interface_usage（纯元数据，经共享缓存），IAnimal 应含实现者 Dog 与调用点 AnimalCaller::Run → Speak
        var result = await DotNetDebuggerMcpCmd.DispatchCliAsync(
            assembly: TestDataPaths.TestSamplesDll, typeName: $"{TestDataPaths.SamplesNamespace}.IAnimal", memberName: "", entityTypes: "", nameContains: "", namespaceContains: "",
            searchString: "", fieldName: "",
            outputDir: "", project: false, nestedDirectories: false, signatures: false, hierarchy: false,
            dependencies: false, callGraph: false, callChain: false, fieldAccess: false, external: false, indirect: false, assemblyInfo: false,
            interfaceUsage: true, genericInstantiations: false,
            token: "", typeToken: "", lines: "", timeoutSeconds: 30, check: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("实现该接口的类型:", result);
        Assert.Contains($"{TestDataPaths.SamplesNamespace}.Dog", result);
        Assert.Contains($"{TestDataPaths.SamplesNamespace}.AnimalCaller::Run → Speak", result);
    }

    [Fact]
    public async Task DispatchCliAsync_gi_输出泛型实例化两段()
    {
        // -gi 分发走 generic_instantiations（纯元数据，经共享缓存），GenericBox 应含成员签名段与 GenericUser 命中
        var result = await DotNetDebuggerMcpCmd.DispatchCliAsync(
            assembly: TestDataPaths.TestSamplesDll, typeName: $"{TestDataPaths.SamplesNamespace}.GenericBox", memberName: "", entityTypes: "", nameContains: "", namespaceContains: "",
            searchString: "", fieldName: "",
            outputDir: "", project: false, nestedDirectories: false, signatures: false, hierarchy: false,
            dependencies: false, callGraph: false, callChain: false, fieldAccess: false, external: false, indirect: false, assemblyInfo: false,
            interfaceUsage: false, genericInstantiations: true,
            token: "", typeToken: "", lines: "", timeoutSeconds: 30, check: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("成员签名中的泛型实例化:", result);
        Assert.Contains($"{TestDataPaths.SamplesNamespace}.GenericUser::", result);
        Assert.Contains("GenericBox<int>", result);
    }

    [Fact]
    public void BuildServerInstructions_含更新报告_简介后接更新报告()
    {
        const string report = "DotNetDebuggerMcp 已是最新版本";
        var text = DotNetDebuggerMcpCmd.BuildServerInstructions(report);

        Assert.StartsWith("## 服务器简介", text);
        Assert.Contains("## 何时使用", text);
        Assert.Contains("## 使用约定", text);
        Assert.EndsWith(report, text);
    }

    [Fact]
    public void BuildServerInstructions_报告为空_仅功能简介()
    {
        var text = DotNetDebuggerMcpCmd.BuildServerInstructions(null);
        Assert.EndsWith("获取。", text); // 简介以使用约定末句收尾，无更新报告段
        Assert.Equal(text, DotNetDebuggerMcpCmd.BuildServerInstructions(""));
    }

    [Fact]
    public void 握手_四族恒全量注入_不再按开关裁剪()
    {
        // 服务端能力族开关已整体移除：握手恒包含四族简介/触发条件/工具前缀，
        // 不再存在「只注入已启用族」的变体（旧护栏拆分到各族的 DoesNotContain 已删除）。
        var text = DotNetDebuggerMcpCmd.BuildServerInstructions(null);
        Assert.Contains("反编译/静态分析", text);
        Assert.Contains("动态调试", text);
        Assert.Contains("UI 调试", text);
        Assert.Contains("原生截图", text);
        Assert.Contains("debug_attach", text);
        Assert.Contains("ui_find", text);
        Assert.Contains("ui_command_execute", text);
        Assert.Contains("screenshot", text);
        Assert.Contains("## 何时使用", text);
        Assert.Contains("## 使用约定", text);
    }

    [Fact]
    public void 握手_触发条件齐备()
    {
        var text = DotNetDebuggerMcpCmd.BuildServerInstructions(null);
        // 触发条件导向：逐族断言「何时使用」，新增能力族漏进握手时本测试失败；仍不逐条列工具
        Assert.Contains("反编译", text);       // 静态分析族
        Assert.Contains("动态调试", text);     // 调试核心
        Assert.Contains("debug_run_to", text); // 调试扩展：运行到目标
        Assert.Contains("debug_set", text);    // 调试扩展：现场改值
        Assert.Contains("debug_evaluate", text);
        Assert.Contains("debug_exceptions(action=set)", text);
        Assert.Contains("action=observe", text);
        Assert.Contains("ui_find", text);      // UI 自动化族
        Assert.Contains("ui_action", text);
        Assert.Contains("ui_launch", text);
        Assert.Contains("Startup Hook", text);
        Assert.Contains("debug_launch(agent=true)", text);
        Assert.Contains("NuGet", text);
        Assert.Contains("SharpSight.Agent.Wpf", text);
        Assert.Contains("SharpSight.Agent.Avalonia", text);
        Assert.Contains("UseSharpSightAgent()", text);
        Assert.Contains("ui_instances", text);
        Assert.Contains("无需重启", text);
        Assert.Contains("仅在新进程启动时", text);
        Assert.Contains("发现记录不等于已验证连接", text);
        Assert.Contains("缺少记录不能证明未注入", text);
        Assert.Contains("ui_hit_test", text);
        Assert.Contains("ui_wheel_event", text);
        Assert.Contains("ui_binding_inspect", text); // 绑定诊断：属性级检查
        Assert.Contains("ui_layout", text);
        Assert.Contains("ui_property_source", text);
        Assert.Contains("ui_appearance", text);
        Assert.Contains("ui_resource_declarations", text);
        Assert.Contains("ui_binding_errors", text);  // 绑定诊断：持续错误历史
        Assert.Contains("ui_runtime_logs", text);
        Assert.Contains("属性等于期望值或相对基线变化时，用 ui_wait", text);
        Assert.Contains("ui_binding_update", text);  // 绑定诊断：显式更新
        Assert.Contains("ui_property_watch", text);  // 属性诊断：有界观察
        Assert.Contains("ui_datacontext", text);     // 运行时对象：DataContext 证据
        Assert.Contains("ui_object_inspect", text);  // 运行时对象：成员结构检查
        Assert.Contains("ui_object_read", text);     // 运行时对象：按引用读值
        Assert.Contains("ui_object_watch", text);    // 运行时对象：有界观察
        Assert.Contains("ui_command_inspect", text); // 运行时命令：发现/CanExecute/票据
        Assert.Contains("ui_command_execute", text); // 运行时命令：一次性票据执行
        Assert.Contains("非求值", text);              // 默认不调用业务 getter/CanExecute
        Assert.Contains("一次性", text);              // 票据消费即失效、不重试
        Assert.Contains("业务完成", text);           // 更新请求已派发 ≠ 业务完成
        Assert.Contains("Unsupported", text);        // 旧 Agent 能力保护引导
        Assert.Contains("screenshot", text);   // 视觉/监视
        Assert.Contains("窗口或元素", text);
        Assert.Contains("原生子表面", text);
        Assert.Contains("原点", text);
        Assert.Contains("frameId", text);
        Assert.Contains("冻结", text);
        Assert.Contains("raise-click", text);
        Assert.Contains("allowForegroundChange", text);
        Assert.Contains("allRoots", text);
        Assert.Contains("tree", text);
        Assert.Contains("OutcomeUnknown", text);
        Assert.Contains("runtime_history", text); // 运行时证据查询：握手必须给 agent 可见入口
        Assert.Contains("includeEvidence=true", text);
        Assert.Contains("## 何时使用", text);
        Assert.DoesNotContain("## 工具一览", text);
    }

    /// <summary>
    /// Phase02-R1 P2-01 命令票据语义合同：握手是 agent 判断「何时该用本服务器」的唯一通道，
    /// 票据一次性边界、新票据非幂等、OutcomeUnknown 先独立核验、ExecuteReturned 仅返回、
    /// CanExecute/显式 getter 有副作用，都必须在握手里可见，否则 agent 会按「可自动重试」误用。
    /// </summary>
    [Fact]
    public void 握手_命令票据语义合同()
    {
        var text = DotNetDebuggerMcpCmd.BuildServerInstructions(null);
        Assert.Contains("TicketUnavailable", text);          // 本次未执行的边界
        Assert.Contains("不能判断此前请求", text);           // 不推断旧请求（含 OutcomeUnknown）结果
        Assert.Contains("不幂等", text);                     // 新票据 = 新的业务执行，不是重试
        Assert.Contains("不要自动重新签发", text);           // OutcomeUnknown 禁止重签再执行
        Assert.Contains("ExecuteReturned", text);            // 仅 Execute 返回
        Assert.Contains("不代表业务完成", text);
        Assert.Contains("重复读取", text);                   // CanExecute/显式 getter 有副作用、WPF 重核重复读取
    }

    /// <summary>
    /// 取测试程序集 ChainTop.Run 的元数据 token，供 -cc 分发用例。
    /// </summary>
    private static string ChainTopRunToken()
    {
        using var fs = File.OpenRead(TestDataPaths.TestSamplesDll);
        using var pe = new PEReader(fs);
        var reader = pe.GetMetadataReader();
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (reader.GetString(type.Name) != "ChainTop") continue;
            foreach (var methodHandle in type.GetMethods())
            {
                if (reader.GetString(reader.GetMethodDefinition(methodHandle).Name) == "Run")
                    return $"0x{MetadataTokens.GetToken(methodHandle):x8}";
            }
        }
        throw new InvalidOperationException("TestSamples 未找到 ChainTop.Run");
    }
}
