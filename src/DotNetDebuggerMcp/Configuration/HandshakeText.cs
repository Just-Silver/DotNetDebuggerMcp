using System.Text;

namespace DotNetDebuggerMcp.Configuration;

/// <summary>
/// MCP 握手 <c>ServerInstructions</c> 的拼装。
/// <para>各块之间空行分隔（Markdown 段落），内部统一用 \n 换行；面向 agent，必须简短（常驻上下文且过长会被截断）。</para>
/// </summary>
internal static class HandshakeText
{
    private const string IntroHeader = "## 服务器简介\n\n";
    private const string IntroLead = "本服务器面向 .NET 程序集与进程，";

    private const string IntroDecompile = "**反编译/静态分析**（程序集还原为 C#、探查类型/成员/调用关系）";
    private const string IntroDebug = "**动态调试**（启动/附加进程，断点、单步、栈/变量实时值，现场改值）";
    private const string IntroUi = "**UI 调试**（仅 WPF/Avalonia 进程内 Agent：控件树、属性、绑定和交互）";
    private const string IntroScreenshot = "**原生截图**（仅 WPF/Avalonia 进程内 Agent）";

    private const string IntroTail = "；反编译与调试引擎均内置，无需外部工具。";

    private const string UseHeader = "\n\n## 何时使用\n\n";
    private const string ConventionHeader = "\n\n## 使用约定\n\n";

    private const string UseDecompile =
        "- **当需要查看 .NET 程序集（.dll/.exe，含无源码或第三方）的 C# 源码、类型结构、成员签名、字符串、调用/引用关系时**，使用反编译与静态分析工具（可先列类型/查签名定位，再按需反编译）。\n";
    private const string UseDebug =
        "- **当需要弄清程序运行期行为（为何抛异常、某条件分支是否执行、变量当前值、调用路径）时**，使用动态调试：反编译定位目标方法取 token → 下断点 → 运行至命中 → 观察调用栈与变量 → 单步；想省去反复设断点可直接 debug_run_to 运行到目标位置。\n" +
        "- 异常断点 `debug_exceptions(action=set)` 会在匹配的 first-chance 异常处暂停目标；`action=observe` 显式启用有界异常阶段观察，不暂停进程，`status` 查询当前配置和已捕获事件。日志中的异常文本不等同于 CLR 异常事件。\n" +
        "- debug_launch 传 commandLine，debug_attach 传 processId。用 debug_wait 核对会话状态，取消只结束等待。debug_session 传 action 收尾。reset 会移除会话，若释放未确认须核对原目标状态。debug_set 仅写入原停点。若提示未执行，先重新确认停点和目标。若为 OutcomeUnknown，先核对原会话、停点和实际值，勿直接重试。debug_launch 对可解析入口的目标会先运行到 Main 入口点停住再返回；入口停顿失败时启动整体失败（不返回半成品会话）。\n" +
        "- **当需要验证某个运行期假设（强制走某分支 / 置空 / 换引用）时**，停点后用 debug_set 改写现场变量或字段再继续；取表达式值用 debug_evaluate、下钻对象结构用 debug_object、复盘整段经过用 debug_timeline。\n";
    private const string UseAgentIntegration =
        "- **WPF/Avalonia（.NET 8+）两种接入方式共用同一套运行时 Agent 能力**。已接入的运行中应用直接用 ui_instances，无需重启或再次注入。\n" +
        "- 可改源码时，NuGet 显式接入：WPF 用 SharpSight.Agent.Wpf（App.OnStartup），Avalonia 用 SharpSight.Agent.Avalonia（AppBuilder 链），调用 UseSharpSightAgent()。\n" +
        "- Startup Hook 免改源码，仅在新进程启动时自动接入。用 ui_launch 普通启动（不附加 CLR）或 debug_launch(agent=true) 调试启动（默认 false）。两者不等 Agent 就绪，Hook 预检失败只附诊断，不影响启动或调试。\n";
    private const string UseUiLead =
        "- 查找或操作控件先用 ui_instances 发现目标，再用 ui_find 查看控件与能力（tree=visual/logical/semantic；allRoots=true 枚举多窗口/Popup；副作用 index 必须带 frameId）。发现记录不等于已验证连接；缺少记录不能证明未注入。";
    private const string UseUiActions = "\n- ui_action 优先用 ui_find 的 node 精确定位。控件语义、command、raise-click 各有独立含义，command 的截止/取消检查只到进入 Execute 前，进入应用回调后超时只停止等待。ExecuteReturned 只确认命令调用返回；Dispatched 只确认派发。ui_input 写属性并可提交绑定，不模拟键盘或失焦。动作日志保留输入预览，绑定更新失败可能返回异常原文。可能改变前台/真实焦点的操作需 allowForegroundChange=true。请用 ui_get/ui_wait 核验业务状态；OutcomeUnknown 先查实际状态，不要直接重试。\n" +
        "- 需要等待控件出现/消失、属性等于期望值或相对基线变化时，用 ui_wait。宿主轮询短采样，只有完整扫描零匹配才确认消失。超时结果区分已知未满足与 Unknown，并保留最后一次有效样本。\n";
    private const string UseUiBinding =
        "- **需要检查控件属性的绑定来源、当前值与验证错误时**，用 ui_binding_inspect（node=instanceId:nodeId + property）读取框架公开证据。\n" +
        "- **需要显式更新绑定或观察属性变化时**：ui_binding_update 只接受 direction=source|target，有业务副作用，Dispatched 只表示更新请求已派发，用 ui_get/ui_wait 核验业务完成。ui_property_watch 一次有界可取消调用，修改者缺少证据时为 Unknown，采集结束后查看退订状态。旧 Agent 缺少这些能力时返回 Unsupported。\n" +
        "- **需要查询应用运行期间发生过的绑定错误时**，用 ui_binding_errors。先以 action=start 启用，再查询采集状态和有界历史，可用 next cursor 增量读取。WPF 沿用现有 trace 配置并接收绑定声明启用的 Validation.Error。Avalonia 启用时需避免应用同时替换日志 sink。当前状态用 ui_binding_inspect 确认。\n";
    private const string UseUiRuntimeLogs =
        "- **需要查询 Agent 实际接收到的进程内框架日志时**，用 ui_runtime_logs(action=start/query/stop)；按时间、级别、类别、来源与文本过滤有界内存历史。采集仅覆盖公开日志通道，不能代表目标应用全部日志；不改应用日志配置。\n";
    private const string UseUiCoordinates = "- **需要查应用内坐标实际命中哪个控件时**，用 ui_find 的 node 引用调用 ui_hit_test。Avalonia 的 ui_wheel_event 将命中节点作为 expectedHit，实时复核一致后派发一次滚轮路由事件。\n";
    private const string UseUiVisualDiagnostics =
        "- **需要当前 UI 布局或样式证据时**，用 ui_find 的完整 node 调用 ui_layout（父级 DIP 布局槽、测量和排列）、ui_property_source（优先级与被动值）、ui_appearance（style/template/theme）或 ui_resource_declarations（精确字符串 Key 声明）。样式、模板和资源的 scan.isComplete、scan.gaps 说明范围内的扫描覆盖，缺省布局字段和优先级表示未知或不适用。style 可按 Setter 属性名筛选，Avalonia template 可按已有节点名称筛选。查询不会强制布局、应用模板或主动求值资源；可能初始化框架系统缓存或空集合。\n";
    private const string UseUiRuntimeObjects =
        "- **需要查看控件 DataContext、运行时对象成员或取值时**：ui_datacontext 读控件与父级 DataContext 证据并返回对象引用；ui_object_inspect 用节点或对象引用查看元数据（非求值），输出运行时代码身份和根类型磁盘关联；ui_object_read 用对象引用显式读取成员或分页读取集合；ui_object_watch 有界观察（node↔datacontext、reference↔property/collection）并另列退订状态。\n"
        + "- 命令诊断用 ui_command_inspect（默认只发现，canExecute 显式调用 CanExecute，prepareExecution 准备一次性票据。WPF 按名称主动检查可能调用自定义 Getter，消费票据重核会重复读取。Getter 与 CanExecute 均可能有业务副作用）。ui_command_execute 只消费票据且 instance 必填。节点命令要求控件及适用的路由目标仍在有效 UI 根。票据约 1 分钟有效、同一张只消费一次。TicketUnavailable 只确认本次消费没有调用 Execute，不能判断此前请求的结果。新票据是新的业务执行、不幂等，OutcomeUnknown 先用 ui_get/ui_wait 独立核验业务状态，不要自动重新签发再执行。ExecuteReturned 仅表示 Execute 返回、不代表业务完成。失败时查看阶段、异常类型和可安全读取的消息。票据不进日志。\n";
    private const string UseScreenshot =
        "- **需要观察 WPF/Avalonia 窗口或元素的框架渲染时**，用 screenshot 原生渲染，按 Agent 的 instance 或目标 pid 寻址。返回同源 PNG（内联或落盘）和图像原点；原生子表面等独立渲染内容可能不在图中。没有可用 Agent 或渲染失败时，不切换截图来源。\n";
    private const string UseScreenshotElementUi = "- 按控件截图先 `ui_find` 取 index/名与帧号；`ui_find` 输出的 `帧: frameId=N` 可回传给 `ui_action`/`ui_input`/`ui_get` 与 screenshot，用于拦截引用旧画面的操作。\n";

    private const string ToolListPrefix = "具体工具清单见 MCP 工具目录（";
    private const string ToolListDecompile = "`decompile` 等语义前缀，静态工具另有 `signature`/`list_types`/`call_*`/`hierarchy`/`dependencies`/`interface_usage`/`field_access`/`search_literals`";
    private const string ToolListDebug = "调试 `debug_*`";
    private const string ToolListUi = "UI `ui_*`（含 `ui_instances` 实例发现与 `ui_launch` 启动注入）";
    private const string ToolListScreenshot = "原生截图 `screenshot`";
    private const string ToolListSuffix = "）。\n";

    private const string ConventionStatic =
        "程序集/目标文件路径基于当前工作目录；反编译与元数据结果带行号、支持 `lines=\"start-end\"` 分页。";
    private const string ConventionDebug =
        "动态调试控制类工具异步返回（带默认超时），进程停点信息用查询类工具（`debug_wait`/`debug_frame`）获取。";
    private const string ConventionDebugFrozen =
        "attach 后冻结在附加执行点。launch 自动运行到可解析的 Main 首指令前，启动钩子可能已执行，此时可用 debug_frame 直接读栈；入口不可解析时冻结在启动期。待绑定断点在模块加载时尝试绑定。继续执行后用 debug_wait(waitSeconds>0) 等待新停点并核对断点编号。";

    /// <summary>UI 段中「可独立用 debug_attach 调试 CLR」的补充句。</summary>
    private const string UseUiDebugIndependent = "可独立用 debug_attach 调试 CLR；进程暂停时不会自动 debug_continue。";

    /// <summary>
    /// 组装握手文本：能力族恒全量注入；<paramref name="updateReport"/> 非空时以空行分隔追加
    /// （「## 更新状态」段自带标题，由 <see cref="UpdateCheck.EnvironmentChecker"/> 组装）。
    /// </summary>
    internal static string Build(string? updateReport)
    {
        var sb = new StringBuilder();
        sb.Append(IntroHeader).Append(IntroLead)
            .Append(IntroDecompile).Append('、').Append(IntroDebug).Append('、').Append(IntroUi).Append('、').Append(IntroScreenshot)
            .Append(IntroTail);
        sb.Append(UseHeader);
        sb.Append(UseDecompile);
        sb.Append(UseDebug);
        sb.Append(UseAgentIntegration);
        sb.Append(UseUiLead).Append(UseUiDebugIndependent);
        sb.Append(UseUiActions);
        sb.Append(UseUiBinding);
        sb.Append(UseUiRuntimeLogs);
        sb.Append(UseUiVisualDiagnostics);
        sb.Append(UseUiCoordinates);
        sb.Append(UseUiRuntimeObjects);
        sb.Append(UseScreenshot).Append(UseScreenshotElementUi);
        sb.Append("- **复查本宿主已采集的运行时证据**，用 `runtime_history` 按实例、种类或时间筛选，`includeEvidence=true` 直接取匹配原件，默认查索引。可按 id 精确读取或续读大片段。操作前须重新取得当前实例和引用。\n");
        sb.Append('\n').Append(ToolListPrefix)
            .Append(ToolListDecompile).Append('，').Append(ToolListDebug).Append('，').Append(ToolListUi).Append('，').Append(ToolListScreenshot)
            .Append(ToolListSuffix);
        sb.Append(ConventionHeader).Append(ConventionStatic).Append(ConventionDebugFrozen).Append(ConventionDebug);

        if (!string.IsNullOrEmpty(updateReport)) sb.Append("\n\n").Append(updateReport);
        return sb.ToString();
    }
}
