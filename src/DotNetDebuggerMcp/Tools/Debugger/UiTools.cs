using DotNetDebuggerMcp.Formatting;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;
using SharpSight.Agent.Core;

using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// WPF/Avalonia 进程内 UI 调试工具。
/// </summary>
[SupportedOSPlatform("windows7.0")]
[McpServerToolType]
public static partial class UiTools
{
    private const string UiVerbOptions =
        "invoke / toggle / select / expand / collapse / scroll / scrollintoview / command / raise-click / focus / windowstate";

    /// <summary>动作日志中写入值的预览上限；超出时保留前缀并标出原长度。</summary>
    private const int MaxLoggedInputValueChars = 120;

    /// <summary>列出已注入运行时 Agent 的目标实例。</summary>
    [McpServerTool]
    [Description("发现 WPF/Avalonia 运行时 Agent 实例。已接入的运行中应用直接调用本工具，无需重启或再次注入。.NET 8+ 两种方式共用相同能力：可改源码时用 NuGet 显式接入，WPF 在 App.OnStartup 用 SharpSight.Agent.Wpf，Avalonia 在 AppBuilder 链用 SharpSight.Agent.Avalonia，调用 UseSharpSightAgent()；免改源码用 ui_launch 或 debug_launch(agent=true) 启动并请求 Startup Hook 自动接入。多实例用 instance=pid 或 InstanceId 指定；发现不代表连接已验证。")]
    public static Task<string> UiInstances(
        [Description("精确匹配 pid 或 InstanceId，也可按进程名/窗口标题过滤（子串忽略大小写）；空=全部。")] string process = "",
        CancellationToken cancellationToken = default)
    {
        const string tool = "ui_instances";
        var args = $"process={process}";
        IReadOnlyList<AgentInstance> all;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            all = AgentClient.Discover();
        }
        catch (OperationCanceledException) { return Task.FromResult(Fail(tool, args, "已取消。", AgentOutcome.Canceled)); }
        catch (Exception ex) { return Task.FromResult(Fail(tool, args, $"Agent 发现失败：{ex.Message}", AgentOutcome.Failed)); }
        var filtered = string.IsNullOrWhiteSpace(process)
            ? all
            : all.Where(i => i.InstanceId == process.Trim()
                             || i.Pid.ToString() == process.Trim()
                             || i.ProcessName.Contains(process.Trim(), StringComparison.OrdinalIgnoreCase)
                             || (i.MainWindowTitle?.Contains(process.Trim(), StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();

        if (filtered.Count == 0)
        {
            var message = all.Count == 0
                ? AgentUi.MissingAgent
                : $"发现 {all.Count} 个运行时 Agent 实例，但当前筛选条件无匹配。请清空或调整 process 后再用 ui_instances 查询。";
            if (!string.IsNullOrWhiteSpace(process))
            {
                try { message = AgentUi.Resolve("", process, missingMessage: message).Error ?? message; }
                catch (Exception ex) { return Task.FromResult(Fail(tool, args, $"Agent 发现失败：{ex.Message}", AgentOutcome.Failed)); }
            }
            return Task.FromResult(Fail(tool, args, message, AgentOutcome.NotExecuted));
        }

        var sb = new StringBuilder();
        sb.Append($"发现运行时 Agent 实例 {filtered.Count} 个（尚未验证连接；多实例请用 instance=pid 指定）：");
        foreach (var instance in filtered)
        {
            sb.AppendLine();
            sb.Append($"pid={instance.Pid} {instance.ProcessName} 框架={instance.Framework} {instance.FrameworkVersion} "
                      + $"标题=「{instance.MainWindowTitle ?? "(无)"}」 instance={instance.InstanceId} 能力={string.Join(",", instance.Capabilities)}");
        }
        return Task.FromResult(Done("ui_instances", $"process={process}", sb.ToString()));
    }

    /// <summary>按进程/窗口条件查找 UI 控件清单（无视觉）。</summary>
    [McpServerTool]
    [Description("由 WPF/Avalonia 进程内 Agent 查找 UI 控件清单（无视觉）。用 text/type/automationId 过滤；title、scope 与 allRoots=true 三选一。返回 index、node（实例与节点的组合引用）、Name、AutoId、patterns、Rect 及 frameId，禁用控件标 [禁用]。执行动作走 ui_action，读值走 ui_get。")]
    public static async Task<string> UiFind(
        [Description("目标进程：pid 或进程名子串（默认空；未提供 instance 时必填）。")] string process = "",
        [Description("窗口标题精确匹配；空 = 该进程首个顶层窗口。")] string title = "",
        [Description("控件文本/名称（Name，子串忽略大小写，也匹配 AutomationId/Text）。")] string text = "",
        [Description("控件类型（Button/Text/Edit/List/ListItem/CheckBox/ComboBox/Window 等；框架别名自动归一）。")] string type = "",
        [Description("AutomationId 精确匹配（可为空）。")] string automationId = "",
        [Description("返回条数上限，默认 50，范围 1-500。")] int limit = 50,
        [Description("限定子树根：以上一次 ui_find 的该 index 元素为根（默认 -1=不限）。大表/长列表建议先 scope。")] int scope = -1,
        [Description("最大层数（相对窗口/scope 根；默认 0=不限）。")] int depth = 0,
        [Description("单次调用超时秒数，默认 5，范围 1-300；目标响应慢时可调大。")] int timeoutSeconds = 5,
        [Description("已注入 Agent 的实例标识（InstanceId 或 pid）；多实例歧义时必填。")] string instance = "",
        [Description("树类型（默认 visual）：visual / logical / semantic。semantic 过滤纯装饰模板元素，保留有业务意义的控件。")] string tree = "visual",
        [Description("是否枚举全部窗口/Popup/独立可视根（默认 false=MainWindow；true 便于发现多窗口/Popup）。")] bool allRoots = false,
        CancellationToken cancellationToken = default)
    {
        var argsText = $"process={process} title={title} text={text} type={type} autoId={automationId} limit={limit} scope={scope} depth={depth} tree={tree} allRoots={allRoots} timeout={timeoutSeconds} instance={instance}";
        if (!TryResolveAgent("ui_find", argsText, process, instance, cancellationToken, out var agent, out var failure))
            return failure;
        return await FindAgentAsync(agent, argsText, title, text, type, automationId, limit, scope, depth, tree, allRoots, timeoutSeconds, cancellationToken);
    }

    private static async Task<string> FindAgentAsync(
        AgentInstance agent, string argsText, string title, string text, string type, string automationId,
        int limit, int scope, int depth, string tree, bool allRoots, int timeoutSeconds, CancellationToken ct)
    {
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail("ui_find", argsText, paused, AgentOutcome.NotExecuted);
        var treeKind = ParseTree(tree);
        if (treeKind is null) return Fail("ui_find", argsText, $"tree 无效：{tree}（可选 visual / logical / semantic）。");
        if ((scope >= 0 || !string.IsNullOrWhiteSpace(title)) && allRoots
            || scope >= 0 && !string.IsNullOrWhiteSpace(title))
            return Fail("ui_find", argsText, "title、scope 与 allRoots=true 不能同时使用；请选择一种树范围。");
        try
        {
            AgentSnapshot? previous = null;
            if (scope >= 0 && !AgentUi.TryGetSnapshot(agent.InstanceId, out previous))
                return Fail("ui_find", argsText, "scope 需要该实例上一次 ui_find 的快照；请先不带 scope 调一次 ui_find。");
            if (scope >= 0 && scope >= previous!.Nodes.Count)
                return Fail("ui_find", argsText, $"scope={scope} 超出上次 ui_find 的 {previous.Nodes.Count} 条结果；请重新 ui_find。");

            var request = new AgentFindRequest(
                Title: string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                Text: string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
                Type: string.IsNullOrWhiteSpace(type) ? null : type.Trim(),
                AutomationId: string.IsNullOrWhiteSpace(automationId) ? null : automationId.Trim(),
                Limit: limit, Depth: depth,
                ScopeNodeId: scope >= 0 ? previous!.Nodes[scope].Id : null,
                Tree: treeKind.Value,
                AllRoots: allRoots);

            var result = await AgentUi.InvokeAsync<AgentFindResult>(
                agent, AgentProtocol.MethodFind, request, timeoutSeconds, ct);
            var snapshot = AgentUi.Store(agent, result, filtered: IsFilteredFind(title, text, type, automationId, scope, depth, allRoots));

            var sb = new StringBuilder();
            sb.Append($"UI 控件清单 进程 {agent.ProcessName}(pid={agent.Pid}) instance={agent.InstanceId} [运行时 Agent {agent.Framework} {agent.FrameworkVersion}] "
                      + $"tree={TreeName(treeKind.Value)} 根={result.Roots?.Count ?? 0} 窗口「{snapshot.WindowTitle ?? title}」共 {result.Total} 个控件"
                      + $"{(result.Truncated ? "（已达上限/可能还有更多）" : "")}"
                      + $"（帧: frameId={snapshot.FrameId}；Rect 为相对窗口设备像素）:");
            AppendAgentNodes(sb, result, snapshot);
            return Done("ui_find", argsText, sb.ToString());
        }
        catch (OperationCanceledException) { return Fail("ui_find", argsText, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent("ui_find", argsText, ex); }
        catch (Exception ex) { return Fail("ui_find", argsText, $"运行时 Agent 查找失败：{ex.Message}", AgentOutcome.Failed); }
    }

    private static void AppendAgentNodes(StringBuilder sb, AgentFindResult result, AgentSnapshot snapshot)
    {
        if (result.Nodes.Count == 0)
        {
            sb.Append("未找到符合条件的控件。可放宽条件（去掉 type/text）或检查窗口标题。");
            return;
        }
        for (var index = 0; index < result.Nodes.Count; index++)
        {
            var node = snapshot.Nodes[index];
            var name = node.Name;
            var automationName = node.AutomationName;
            var autoId = node.AutomationId;
            sb.AppendLine();
            sb.Append($"[{index}] {node.Type} Name={name} AutoName={automationName} AutoId={(string.IsNullOrEmpty(autoId) ? "（无）" : autoId)} "
                      + $"patterns={node.Patterns ?? "（无）"}{(node.IsEnabled ? "" : " [禁用]")} "
                      + $"parent={(node.ParentId?.ToString() ?? "（根）")} depth={node.Depth} root={node.RootId} tree={TreeName(node.Tree)} "
                      + $"Rect=({FormatRect(node.Bounds)}) node={FormatNodeReference(snapshot.InstanceId, node.Id)}");
            if (!string.IsNullOrEmpty(node.Text))
            {
                var text = node.Text;
                text = text.Length > 120 ? text[..119] + "…" : text;
                sb.Append($" Text={text}");
            }
            if (node.Commands is { Count: > 0 })
                sb.Append($" commands={string.Join(",", node.Commands)}");
            if (!string.IsNullOrEmpty(node.DataContextType))
                sb.Append($" DataContext={node.DataContextType}");
        }
        if (result.Total > result.Nodes.Count)
            sb.AppendLine().Append($"已达上限 {result.Nodes.Count} 条——可加 text/type 条件缩小范围，或用 limit 放大。");
        sb.AppendLine().Append("操作：ui_action（含 command）/ ui_input（写值并提交绑定）/ ui_get（读值/binding）；动作后用 ui_wait 确认状态变化。");
    }

    private static string FormatRect(AgentRect? rect)
        => rect is null ? "" : $"{rect.X:0.#},{rect.Y:0.#},{rect.Width:0.#},{rect.Height:0.#}";

    /// <summary>对 UI 控件执行语义动作（真实操作，有产线副作用）。</summary>
    [McpServerTool]
    [Description("由 WPF/Avalonia 进程内 Agent 按 verb 执行控件语义动作、命令或 Click 路由事件。优先用 ui_find 的 node 精确定位，index 必须带 frameId。command 执行命令并在 CanExecute 前后核验目标、在进入 CanExecute 与 Execute 前复核截止/取消，ExecuteReturned 表示同步调用已返回；raise-click 只派发 Click。focus/windowstate 等可能改变真实前台或键盘焦点，需显式授权。应用处理器也可能改变焦点。Dispatched 只确认派发，业务状态请用 ui_get/ui_wait 核验。OutcomeUnknown 先查实际状态。")]
    public static async Task<string> UiAction(
        [Description("目标进程：pid 或进程名子串（默认空；未提供 node 或 instance 时必填）。")] string process = "",
        [Description("操作（必填；默认空）：" + UiVerbOptions + "。不支持时不改用其他操作。")] string verb = "",
        [Description("上次 ui_find 返回序号（>=0 优先于 name/type 定位；默认 -1 用 name/type）。")] int index = -1,
        [Description("控件名/文本（Name/AutomationId/Text 子串忽略大小写）。")] string name = "",
        [Description("控件类型（Button/Text/Edit/List 等）。")] string type = "",
        [Description("ui_find 帧号（默认 0）；使用 index 时必填，过期则拒绝。")] int frameId = 0,
        [Description("滚动方向（verb=scroll 时必填）：up / down。")] string direction = "",
        [Description("滚动行数（verb=scroll 用，默认 0=3，范围 1-100）。")] int lines = 0,
        [Description("窗口状态（verb=windowstate 时必填）：normal / maximized / minimized。")] string windowstate = "",
        [Description("verb=command 时可选的命令属性名；省略则要求控件只有一个命令槽。")] string commandName = "",
        [Description("定位和动作共用的总预算秒数，默认 5，范围 1-300。")]
        int timeoutSeconds = 5,
        [Description("已注入 Agent 的实例标识（InstanceId 或 pid）；多实例歧义时必填。")] string instance = "",
        [Description("允许该操作改变真实前台或键盘焦点（默认 false）；focus / windowstate 必须显式开启，其他存在相同风险的操作也会拒绝未授权调用。")] bool allowForegroundChange = false,
        [Description("ui_find 返回的 node=instanceId:nodeId（默认空）。精确定位时只传 node，可选同一完整 instance；不能与 process/index/name/type/frameId 合用。")]
        string node = "",
        CancellationToken cancellationToken = default)
    {
        var deadlineUtc = AgentUi.RequestDeadline(timeoutSeconds);
        var argsText = $"process={process} verb={verb} node={node} index={index} name={name} type={type} frameId={frameId} direction={direction} lines={lines} windowstate={windowstate} commandName={commandName} timeout={timeoutSeconds} instance={instance} allowForegroundChange={allowForegroundChange}";
        int? explicitNodeId = null;
        if (!string.IsNullOrWhiteSpace(node))
        {
            if (index != -1 || frameId != 0 || !string.IsNullOrWhiteSpace(process)
                || !string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(type))
                return Fail("ui_action", argsText, "node 不能与 process、index、frameId、name 或 type 合用。");
            if (!TryParsePointReference(node, instance, out var instanceId, out var nodeId, out var error))
                return Fail("ui_action", argsText, error);
            instance = instanceId;
            explicitNodeId = nodeId;
        }
        if (!TryResolveAgent("ui_action", argsText, process, instance, cancellationToken, out var agent, out var failure))
            return failure;
        return await ActionAgentAsync(agent, argsText, verb, index, name, type, frameId, direction, lines, windowstate,
            commandName, allowForegroundChange, explicitNodeId, deadlineUtc, cancellationToken);
    }

    private static async Task<string> ActionAgentAsync(
        AgentInstance agent, string argsText, string verb, int index, string name, string type, int frameId,
        string direction, int lines, string windowstate, string commandName,
        bool allowForegroundChange, int? explicitNodeId, DateTime deadlineUtc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(verb))
            return Fail("ui_action", argsText, $"verb 不能为空（可选 {UiVerbOptions}）。");
        var operation = verb.Trim().ToLowerInvariant();
        if (operation is "rightclick" or "doubleclick")
            return Fail("ui_action", argsText, "当前不支持右键或双击。", AgentOutcome.Unsupported);
        if (operation is "pointer-events")
            return Fail("ui_action", argsText, "当前不支持此指针输入操作。", AgentOutcome.Unsupported);
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail("ui_action", argsText, paused, AgentOutcome.NotExecuted);

        var sendingAction = false;
        try
        {
            if (index >= 0 && frameId == 0)
                return Fail("ui_action", argsText,
                    "index 定位的副作用操作必须同时传 ui_find 返回的 frameId，避免旧序号被静默套用到新快照；请重新 ui_find 后带上 frameId。");
            var nodeId = explicitNodeId ?? await ResolveActionNodeIdAsync(agent, operation, index, name, type, frameId, deadlineUtc, ct);
            if (AgentUi.DebuggerPausedReason(agent) is { } newlyPaused)
                return Fail("ui_action", argsText, newlyPaused, AgentOutcome.NotExecuted);

            var request = new AgentActionRequest(
                NodeId: nodeId,
                Verb: operation,
                Direction: direction,
                Lines: lines,
                WindowState: windowstate,
                CommandName: string.IsNullOrWhiteSpace(commandName) ? null : commandName.Trim(),
                AllowForegroundChange: allowForegroundChange);

            sendingAction = true;
            var result = await AgentUi.InvokeUntilAsync<AgentActionResult>(
                agent, AgentProtocol.MethodAction, request, deadlineUtc, ct);
            var text = result.Message
                       + $"\n结果: {result.Outcome}"
                       + $"\n机制: {result.Mechanism}"
                       + $"\n目标: {FormatNodeReference(agent.InstanceId, nodeId)}"
                       + (result.Stage is null ? "" : $"\n阶段: {result.Stage}")
                       + (string.IsNullOrEmpty(result.State) ? "" : $"\n状态: {result.State}");
            return Done("ui_action", argsText, text);
        }
        catch (OperationCanceledException) { return Fail("ui_action", argsText, "已取消。", AgentOutcome.Canceled); }
        catch (AgentCallException ex) when (!sendingAction && ex.Outcome == AgentOutcome.OutcomeUnknown)
        {
            return Fail("ui_action", argsText, "目标查询结果未知，未发送动作请求。", AgentOutcome.NotExecuted);
        }
        catch (AgentException ex) { return FailAgent("ui_action", argsText, ex); }
        catch (Exception ex) { return Fail("ui_action", argsText, $"运行时 Agent 操作失败：{ex.Message}", AgentOutcome.Failed); }
    }

    private static async Task<int> ResolveActionNodeIdAsync(AgentInstance agent, string verb, int index, string name,
        string type, int frameId, DateTime deadlineUtc, CancellationToken ct)
    {
        if (index >= 0 || frameId != 0)
        {
            if (!AgentUi.TryGetSnapshot(agent.InstanceId, out var snapshot))
                throw new AgentException("index/frameId 需要该实例上一次 ui_find 的快照；请先 ui_find。", AgentOutcome.Rejected);
            if (frameId != snapshot.FrameId)
                throw new AgentException($"frameId={frameId} 已过期（当前 {snapshot.FrameId}）；请重新 ui_find。", AgentOutcome.Rejected);
            if (index >= 0)
                return AgentUi.ResolveNode(snapshot, index, name, type).Id;
            if (verb == "windowstate" && string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(type))
                return snapshot.WindowNodeId;
            return AgentUi.ResolveNode(snapshot, index, name, type).Id;
        }

        if (verb == "windowstate" && string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(type))
            return (await AgentUi.EnsureSnapshotAsync(agent, deadlineUtc, ct)).WindowNodeId;
        return (await AgentUi.ResolveNodeAsync(agent, name, type, deadlineUtc, ct)).Id;
    }

    /// <summary>对 UI 控件写入值（真实操作，有产线副作用）。</summary>
    [McpServerTool]
    [Description("由 WPF/Avalonia 进程内 Agent 写入控件属性（value），不模拟键盘。commit=true（默认）额外显式请求提交绑定，不靠失焦；commit=false 不主动提交，控件原有绑定仍可能随值更新。index 必须带 frameId。动作日志保留输入参数的有界预览，包括未执行的请求。")]
    public static async Task<string> UiInput(
        [Description("目标进程：pid 或进程名子串（默认空；未提供 instance 时必填）。")] string process = "",
        [Description("要写入的值；**空字符串表示清空输入框**（是否允许由控件/provider 决定）。")] string value = "",
        [Description("上次 ui_find 返回序号（>=0 优先于 name/type 定位；默认 -1 用 name/type）。")] int index = -1,
        [Description("控件名/文本（Name/AutomationId/Text 子串忽略大小写）。")] string name = "",
        [Description("控件类型（Edit/ComboBox/Slider 等）。")] string type = "",
        [Description("写值后是否主动提交支持的绑定（默认 true）；不模拟失焦。")] bool commit = true,
        [Description("ui_find 帧号（默认 0）；使用 index 时必填，过期则拒绝。")] int frameId = 0,
        [Description("定位和写值共用的总预算秒数，默认 5，范围 1-300。")]
        int timeoutSeconds = 5,
        [Description("已注入 Agent 的实例标识（InstanceId 或 pid）；多实例歧义时必填。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        var deadlineUtc = AgentUi.RequestDeadline(timeoutSeconds);
        var argsText = $"process={process} value={FormatLoggedInputValue(value)} index={index} name={name} type={type} commit={commit} frameId={frameId} timeout={timeoutSeconds} instance={instance}";
        if (!TryResolveAgent("ui_input", argsText, process, instance, cancellationToken, out var agent, out var failure))
            return failure;
        return await InputAgentAsync(agent, argsText, value, index, name, type, commit, frameId, deadlineUtc, cancellationToken);
    }

    private static async Task<string> InputAgentAsync(
        AgentInstance agent, string argsText, string value, int index, string name, string type,
        bool commit, int frameId, DateTime deadlineUtc, CancellationToken ct)
    {
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail("ui_input", argsText, paused, AgentOutcome.NotExecuted);
        var sendingWrite = false;
        try
        {
            if (index >= 0 && frameId == 0)
                return Fail("ui_input", argsText,
                    "index 定位的副作用操作必须同时传 ui_find 返回的 frameId，避免旧序号被静默套用到新快照；请重新 ui_find 后带上 frameId。");
            var nodeId = await ResolveActionNodeIdAsync(agent, "", index, name, type, frameId, deadlineUtc, ct);
            if (AgentUi.DebuggerPausedReason(agent) is { } newlyPaused)
                return Fail("ui_input", argsText, newlyPaused, AgentOutcome.NotExecuted);
            var request = new AgentInputRequest(nodeId, value, commit);
            sendingWrite = true;
            var result = await AgentUi.InvokeUntilAsync<AgentInputResult>(
                agent, AgentProtocol.MethodInput, request, deadlineUtc, ct);
            var text = result.Message
                       + $"\n结果: {result.Outcome}"
                       + (result.BindingPath is null ? "" : $"\n绑定: {result.BindingPath}")
                       + (result.ValidationErrors is { Count: > 0 }
                           ? "\n校验: " + string.Join("；", result.ValidationErrors)
                           : "");
            return Done("ui_input", argsText, text);
        }
        catch (OperationCanceledException) { return Fail("ui_input", argsText, "已取消。", AgentOutcome.Canceled); }
        catch (AgentCallException ex) when (!sendingWrite && ex.Outcome == AgentOutcome.OutcomeUnknown)
        {
            return Fail("ui_input", argsText, "目标查询结果未知，未发送写值请求。", AgentOutcome.NotExecuted);
        }
        catch (AgentException ex) { return FailAgent("ui_input", argsText, ex); }
        catch (Exception ex) { return Fail("ui_input", argsText, $"运行时 Agent 写值失败：{ex.Message}", AgentOutcome.Failed); }
    }

    /// <summary>读取 UI 控件状态（只读，无副作用）。</summary>
    [McpServerTool]
    [Description("由 WPF/Avalonia 进程内 Agent 读取控件状态（只读）。what 必填：value/name/toggle/selected/expandstate/rangevalue/enabled/offscreen/rect/helptext/binding。定位用 ui_find 的 index 或 name/type。")]
    public static async Task<string> UiGet(
        [Description("目标进程：pid 或进程名子串（默认空；未提供 instance 时必填）。")] string process = "",
        [Description("要读取的状态（必填）：value/name/toggle/selected/expandstate/rangevalue/enabled/offscreen/rect/helptext/binding。")] string what = "",
        [Description("上次 ui_find 返回序号（>=0 优先于 name/type 定位；默认 -1 用 name/type）。")] int index = -1,
        [Description("控件名/文本（Name/AutomationId/Text 子串忽略大小写）。")] string name = "",
        [Description("控件类型（Edit/CheckBox/List 等）。")] string type = "",
        [Description("可交互性护栏（可省略；非 0 且非当前帧（旧画面）会拒绝并提示重新 ui_find/screenshot）。")] int frameId = 0,
        [Description("单次调用超时秒数，默认 5，范围 1-300。")] int timeoutSeconds = 5,
        [Description("已注入 Agent 的实例标识（InstanceId 或 pid）；多实例歧义时必填。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        var argsText = $"process={process} what={what} index={index} name={name} type={type} frameId={frameId} timeout={timeoutSeconds} instance={instance}";
        if (!TryResolveAgent("ui_get", argsText, process, instance, cancellationToken, out var agent, out var failure))
            return failure;
        return await GetAgentAsync(agent, argsText, what, index, name, type, frameId, timeoutSeconds, cancellationToken);
    }

    private static async Task<string> GetAgentAsync(
        AgentInstance agent, string argsText, string what, int index, string name, string type,
        int frameId, int timeoutSeconds, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(what))
            return Fail("ui_get", argsText, "what 不能为空：value/name/toggle/selected/expandstate/rangevalue/enabled/offscreen/rect/helptext/binding。");
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return Fail("ui_get", argsText, paused, AgentOutcome.NotExecuted);
        try
        {
            AgentNode node;
            if (index >= 0 || frameId != 0)
            {
                if (!AgentUi.TryGetSnapshot(agent.InstanceId, out var snapshot))
                    return Fail("ui_get", argsText, "index/frameId 需要该实例上一次 ui_find 的快照；请先 ui_find。");
                if (frameId != 0 && frameId != snapshot.FrameId)
                    return Fail("ui_get", argsText, $"frameId={frameId} 已过期（当前 {snapshot.FrameId}）；请重新 ui_find。");
                node = AgentUi.ResolveNode(snapshot, index, name, type);
            }
            else
            {
                node = await AgentUi.ResolveNodeAsync(agent, name, type, AgentUi.RequestDeadline(timeoutSeconds), ct);
            }

            var result = await AgentUi.InvokeAsync<AgentGetResult>(
                agent, AgentProtocol.MethodGet, new AgentGetRequest(node.Id, what.Trim()), timeoutSeconds, ct);
            var text = $"what={what.Trim()} → {result.Value}\n结果: {result.Outcome}";
            if (!string.IsNullOrEmpty(result.Detail)) text += $"\n{result.Detail}";
            return Done("ui_get", argsText, text);
        }
        catch (OperationCanceledException) { return Fail("ui_get", argsText, "已取消。", AgentOutcome.Canceled); }
        catch (AgentException ex) { return FailAgent("ui_get", argsText, ex); }
        catch (Exception ex) { return Fail("ui_get", argsText, $"运行时 Agent 读值失败：{ex.Message}", AgentOutcome.Failed); }
    }

    private static bool TryResolveAgent(string tool, string args, string process, string instance, CancellationToken ct,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AgentInstance? agent, out string failure)
    {
        agent = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var resolution = AgentUi.Resolve(process, instance);
            agent = resolution.Instance;
            if (agent is not null)
            {
                failure = "";
                return true;
            }
            var target = string.IsNullOrWhiteSpace(instance) ? process : instance;
            var paused = int.TryParse(target, out var pid) && resolution.Status != AgentDiscoveryStatus.Conflict
                && (string.IsNullOrWhiteSpace(process) || string.IsNullOrWhiteSpace(instance) || string.Equals(process.Trim(), instance.Trim(), StringComparison.Ordinal))
                ? AgentUi.DebuggerPausedReason(pid) : null;
            failure = Fail(tool, args, paused ?? resolution.Error ?? AgentDiscovery.UnknownInjection, AgentOutcome.NotExecuted);
        }
        catch (OperationCanceledException) { failure = Fail(tool, args, "已取消。", AgentOutcome.Canceled); }
        catch (Exception ex) { failure = Fail(tool, args, $"运行时 Agent 解析失败：{ex.GetType().Name}: {ex.Message}", AgentOutcome.NotExecuted); }
        return false;
    }

    private static string FailAgent(string tool, string args, AgentException ex)
        => LogFailure(tool, args, AgentFailureText.Format(ex));

    private static string Done(string tool, string args, string result, string? logSummary = null)
    {
        DebugSessionService.Manager.Actions.Log(
            tool,
            args,
            Summarize(logSummary ?? result));
        return result;
    }

    private static string Fail(string tool, string args, string message, AgentOutcome outcome = AgentOutcome.Rejected)
        => LogFailure(tool, args, $"{message}\n结果: {outcome}");

    private static string LogFailure(string tool, string args, string message)
    {
        DebugSessionService.Manager.Actions.Log(
            tool,
            args,
            "fail: " + Summarize(message));
        return message;
    }

    private static AgentTreeKind? ParseTree(string tree)
    {
        var value = (tree ?? "").Trim().ToLowerInvariant();
        if (value.Length == 0) value = "visual";
        return value switch
        {
            "visual" => AgentTreeKind.Visual,
            "logical" => AgentTreeKind.Logical,
            "semantic" => AgentTreeKind.Semantic,
            _ => null,
        };
    }

    private static bool IsFilteredFind(
        string title, string text, string type, string automationId, int scope, int depth, bool allRoots)
        => !string.IsNullOrWhiteSpace(title)
           || !string.IsNullOrWhiteSpace(text)
           || !string.IsNullOrWhiteSpace(type)
           || !string.IsNullOrWhiteSpace(automationId)
           || scope >= 0
           || depth > 0
           || !allRoots; // 未枚举全部根时可能漏掉其他窗口/Popup 的同名控件

    private static string TreeName(AgentTreeKind tree) => tree switch
    {
        AgentTreeKind.Logical => "logical",
        AgentTreeKind.Semantic => "semantic",
        _ => "visual",
    };

    private static string Summarize(string text)
    {
        if (text.Length <= 160) return text;
        return text.Substring(0, 157) + "...";
    }

    private static string FormatLoggedInputValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "<空字符串>";
        return value.Length <= MaxLoggedInputValueChars
            ? value
            : $"{value[..MaxLoggedInputValueChars]}…（共 {value.Length} 字符）";
    }
}
