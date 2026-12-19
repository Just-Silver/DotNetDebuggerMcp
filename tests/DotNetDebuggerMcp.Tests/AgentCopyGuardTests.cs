using DotNetDebuggerMcp.Tools.Debugger;
using DotNetDebuggerMcp.Tools.Screenshot;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Reflection;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// V4 语料回归护栏：反射读各 debug_* 工具方法 [Description]（agent 唯一直接可见的契约面），
/// 断言其保留「提示语 → 期望动作」关键引导片段，防 R1-R8 修复文案与新工具提示语悄悄退化。
/// 纯内存、不触碰静态单例（不触 AppServices 静态状态），故不挂 [Collection("AppServices")]。
/// 只断关键片段 Contains，不做全文精确匹配（高脆）；改关键提示文案必须同步改 ContractData，否则即红。
/// </summary>
public sealed class AgentCopyGuardTests
{
    // 每对 = (工具方法名, Description 必含关键片段) —— 语料契约，改文案须同步改此处（低脆：只锁关键引导词）
    public static TheoryData<string, string> ContractData => new()
    {
        { nameof(DebugControlTool.DebugStep), "debug_wait" },          // step 提交后引导「用 debug_wait 等停」
        { nameof(DebugRunToTool.DebugRunTo), "临时断点" },              // run_to 一次性临时断点语义（命中即移除）
        { nameof(DebugSessionTool.DebugLaunch), "冻结在 Main 前" },     // launch 早期冻结语义（无需目标配合）
        { nameof(DebugControlTool.DebugWait), "当前会话状态" },             // 读栈/变量前先 debug_wait 确认 Stopped
        { nameof(DebugSessionTool.DebugSession), "强制结束" },        // debug_session(action=terminate) 结束目标进程（区别于 disconnect）
        { nameof(DebugSessionTool.DebugModules), "已加载的模块" },      // debug_modules 列已加载模块（断点定位排障）
        { nameof(DebugInspectTool.DebugFrame), "$exception" },      // 异常停点观察口
        { nameof(DebugBreakpointTool.DebugBreakpoint), "绑定" },    // list 返回含绑定状态
        { nameof(DebugExceptionTool.DebugExceptions), "first-chance" }, // 异常断点语义
        // W1/V3/D1 已落地工具补录（描述已含片段，直接固化进契约）：
        { nameof(DebugSetTool.DebugSet), "原值" },                      // 改值返回「原值 → 新值」回显
        { nameof(DebugSetTool.DebugSet), "风险" },                      // 改值副作用风险提示（写内存可能崩溃）
        { nameof(DebugTimelineTool.DebugTimeline), "时间线" },          // 统一时间线语义
        { nameof(DebugObjectTool.DebugObject), "depth" },               // 受控递归下钻参数
        { nameof(UiTools.UiInstances), "instance=pid" },                 // 多实例必须能发现并要求精确指定
        { nameof(UiTools.UiInstances), "SharpSight.Agent.Wpf" },
        { nameof(UiTools.UiInstances), "SharpSight.Agent.Avalonia" },
        { nameof(UiTools.UiInstances), "UseSharpSightAgent()" },
        { nameof(UiTools.UiInstances), "无需重启" },
        { nameof(UiTools.UiInstances), "debug_launch(agent=true)" },
        { nameof(UiLaunchTool.UiLaunch), "NuGet" },
        { nameof(DebugSessionTool.DebugLaunch), "NuGet" },
        { nameof(UiTools.UiFind), "控件清单" },                         // ui_find 返回文本控件清单（无视觉）
        { nameof(UiTools.UiFind), "无视觉" },
        { nameof(UiTools.UiFind), "patterns" },                          // ui_find 输出能力清单
        { nameof(UiTools.UiFind), "[禁用]" },                            // 禁用控件在清单行尾标出（2026-10-26 误诊修复）
        { nameof(UiTools.UiAction), "verb" },                            // ui_action 语义动词
        { nameof(UiTools.UiAction), "raise-click" },
        { nameof(UiTools.UiAction), "Dispatched" },
        { nameof(UiTools.UiInput), "value" },                            // ui_input 写入值
        { nameof(UiTools.UiInput), "不靠失焦" },
        { nameof(UiTools.UiGet), "what" },                               // ui_get 读取状态
        { nameof(UiTools.UiWait), "同一节点" },
        // Phase04 UI 条件等待（2026-12-10）：三值与证据边界合同。
        { nameof(UiTools.UiWait), "截断" },                              // absent 必须完整扫描，截断不判消失
        { nameof(UiTools.UiWait), "不冒用" },                             // changed 固定 Id，重建不冒用
        { nameof(UiTools.UiWait), "Unknown" },                            // 终态三值区分
        { nameof(UiTools.UiBindingInspect), "观察事实" },                // 绑定诊断采用公开观察证据
        { nameof(UiTools.UiBindingInspect), "不能证明绑定路径" },         // dataContextPath 探测不等于绑定证据
        { nameof(UiTools.UiBindingUpdate), "业务完成" },                  // Dispatched 只是更新请求已派发
        { nameof(UiTools.UiPropertyWatch), "Unknown" },                   // 变更修改者缺证据不得断言
        { nameof(UiTools.UiPropertyWatch), "退订状态" },                   // 采集完成与 Dispatcher 退订可分离判读
        // Phase02 运行时对象/命令诊断（2026-12-09）：
        { nameof(UiTools.UiDataContext), "父级" },                        // DataContext 输出含父级对比证据
        { nameof(UiTools.UiObjectInspect), "非求值" },                     // 默认不调用业务 getter/命令
        { nameof(UiTools.UiObjectRead), "可能执行应用代码" },          // path/field/分页显式读取会执行业务代码的提示
        { nameof(UiTools.UiObjectWatch), "退订状态" },                     // 观察采集与退订分离判读（旧 Cleanup 约定）
        { nameof(UiTools.UiCommandInspect), "一次性票据" },                // prepareExecution 才返回票据
        { nameof(UiTools.UiCommandExecute), "一次性" },                    // 票据消费即失效、不重试
        // Phase02-R1 P2-01 命令票据/副作用语义合同（2026-12-09）：
        { nameof(UiTools.UiCommandInspect), "副作用" },                   // CanExecute/显式 getter 会执行应用代码
        { nameof(UiTools.UiCommandInspect), "重核" },                      // WPF 执行前关联重核会重复读取命令属性 getter
        { nameof(UiTools.UiCommandInspect), "TargetUnsupported" },         // 路由目标不可证时返回且不提供绕过方式
        { nameof(UiTools.UiCommandExecute), "不能判断" },                  // TicketUnavailable 只确认本次没调用 Execute
        { nameof(UiTools.UiCommandExecute), "不幂等" },                    // 新票据是新的业务执行，不是重试
        { nameof(UiTools.UiCommandExecute), "不代表业务完成" },            // ExecuteReturned 仅表示 Execute 返回
        { nameof(UiTools.UiCommandExecute), "OutcomeUnknown" },            // 先独立核验业务状态、禁止自动重签再执行
        { nameof(ScreenshotTool.Screenshot), "PNG" },
        { nameof(ScreenshotTool.Screenshot), "Agent" },
        // P1–P6 修复补录（2026-10-15）：
        { nameof(DebugSessionTool.DebugLaunch), "直接读栈" },            // P1：冻结态即可读栈
        { nameof(DebugSessionTool.DebugAttach), "直接读栈" },            // P1：attach 冻结即可读栈
        { nameof(DebugSessionTool.DebugAttach), "已有活动会话" },        // P2：已有会话拒绝
        { nameof(DebugSessionTool.DebugSession), "不杀目标" },         // P2：debug_session(action=reset) 不杀目标
        { nameof(DebugInspectTool.DebugFrame), "全部托管线程" },         // P1：all/冻结态列全部线程
        // Phase04 运行时日志工具合同（2026-12-10）：
        { nameof(UiRuntimeLogTool.UiRuntimeLogs), "不是目标进程的全部日志" }, // 覆盖边界：只含框架公开通道送达内容
        { nameof(UiRuntimeLogTool.UiRuntimeLogs), "不含任意对象值" },         // 文本只保留模板/字符串与标量参数
        { nameof(UiRuntimeLogTool.UiRuntimeLogs), "不改开关" },               // WPF 被动：不改 Switch/Refresh/其他监听器
        { nameof(UiRuntimeLogTool.UiRuntimeLogs), "旧 Agent 返回 Unsupported" },
    };

    // 每项 = (工具方法名, 参数名, 该参数 Description 必含关键片段) —— 参数级契约。
    // 锁「agent 据以正确调用」的关键事实：默认值、取值域、护栏语义；改参数说明必须同步改此处。
    public static TheoryData<string, string, string> ParamContractData => new()
    {
        { nameof(DebugSessionTool.DebugLaunch), "agent", "NuGet" },
        { nameof(ScreenshotTool.Screenshot), "mode", "auto" },             // 模式推断默认值
        { nameof(ScreenshotTool.Screenshot), "frameId", "ui_find" },
        { nameof(ScreenshotTool.Screenshot), "filePath", "落盘" },
        { nameof(UiTools.UiAction), "frameId", "必填" },
        { nameof(UiTools.UiInput), "frameId", "必填" },
        { nameof(UiTools.UiGet), "frameId", "旧画面" },
        { nameof(UiTools.UiBindingUpdate), "direction", "source" },
        { nameof(UiTools.UiBindingInspect), "dataContextPath", "独立读数" },
        { nameof(UiTools.UiPropertyWatch), "durationMilliseconds", "100-15000" },
        { nameof(UiTools.UiPropertyWatch), "timeoutSeconds", "自动" },
        { nameof(UiTools.UiCommandExecute), "instance", "必填" },         // 票据只归属产出实例
        { nameof(UiTools.UiCommandExecute), "ticket", "一次性" },          // 消费即失效
        { nameof(UiTools.UiCommandInspect), "canExecute", "默认 false" },  // 默认非求值
        { nameof(UiTools.UiCommandInspect), "canExecute", "副作用" },      // 显式查询会执行应用代码（P2-01）
        { nameof(UiTools.UiCommandInspect), "prepareExecution", "默认 false" },
        { nameof(UiTools.UiObjectWatch), "durationMilliseconds", "2000" },
        { nameof(UiTools.UiObjectInspect), "reference", "二选一" },        // 节点与对象引用互斥
        // Phase04 UI 条件等待参数合同（2026-12-10）：
        { nameof(UiTools.UiWait), "condition", "present" },               // 默认条件
        { nameof(UiTools.UiWait), "property", "IsEnabled" },              // 标量白名单
        { nameof(UiTools.UiWait), "value", "indeterminate" },             // IsChecked 期望值取值域
        { nameof(UiTools.UiWait), "timeoutSeconds", "剩余预算" },          // 共用绝对截止、逐次剩余预算
        // Phase04 运行时日志参数合同（2026-12-10）：
        { nameof(UiRuntimeLogTool.UiRuntimeLogs), "action", "query（默认）" },          // 默认查询语义
        { nameof(UiRuntimeLogTool.UiRuntimeLogs), "level", "最低级别" },                // 级别过滤是下界语义
        { nameof(UiRuntimeLogTool.UiRuntimeLogs), "category", "System.Windows.Data" },   // WPF 类别=TraceSource 真实名
    };

    [Theory]
    [MemberData(nameof(ContractData))]
    public void ToolDescription_KeepsCriticalCopy(string methodName, string fragment)
    {
        var method = FindToolMethod(methodName);
        var description = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
        Assert.NotNull(description); // 工具方法必须带 [Description]
        Assert.Contains(fragment, description, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ParamContractData))]
    public void ToolParameter_KeepsCriticalCopy(string methodName, string paramName, string fragment)
    {
        var parameter = FindToolMethod(methodName).GetParameters().Single(p => p.Name == paramName);
        var description = parameter.GetCustomAttribute<DescriptionAttribute>()?.Description;
        Assert.False(string.IsNullOrWhiteSpace(description)); // 参数必须带 [Description]
        Assert.Contains(fragment, description!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 命令工具的 [Description] 不得出现「改用 ui_action 绕过」类引导：TargetUnsupported 是证据边界，
    /// 引导换动作执行会让 agent 绕过本次未完成的核验（Phase02-R1 P2-01）。
    /// </summary>
    [Fact]
    public void 命令工具描述不引导改用其他动作绕过()
    {
        foreach (var name in new[] { nameof(UiTools.UiCommandInspect), nameof(UiTools.UiCommandExecute) })
        {
            var description = FindToolMethod(name).GetCustomAttribute<DescriptionAttribute>()!.Description;
            Assert.DoesNotContain("ui_action", description, StringComparison.Ordinal);
        }
    }

    private static MethodInfo FindToolMethod(string methodName)
        => typeof(DebugControlTool).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Single(m => m.Name == methodName && m.GetCustomAttribute<McpServerToolAttribute>() is not null);
}
