using SharpSight.Agent.Core;
using DotNetDebuggerMcp.Configuration;
using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using System.ComponentModel;
using System.Text;

namespace DotNetDebuggerMcp.Tools.Screenshot;

/// <summary>
/// screenshot 工具：只走已注入运行时 Agent（WPF/Avalonia）的框架原生离屏渲染（不抢焦点、不注入系统输入）。
/// 不要求调试会话、不入缓存、不过 ToolPipeline、不写 Actions。
/// 宿主职责：模式/目标校验、运行时 Agent 解析、实际窗口标题核对、单快照 frameId、头部组装、PNG 同源输出。
/// 每个阶段最多向 Agent 发一次只读查询（find/screenshot），协议/连接/超时错误原样返回、不重试；
/// 显式 frameId 时节点与输出帧都取自同一份 ui_find 快照。
/// 不提供屏幕/桌面/外部 UIA 截图路径；原生子表面（HwndHost/NativeControlHost/WebView 等）可能未被捕获。
/// 返回 Task&lt;CallToolResult&gt; 是「工具返回 Task&lt;string&gt;」铁律的图片类例外，错误仍为纯文本且不设 IsError。
/// </summary>
[McpServerToolType]
public static class ScreenshotTool
{
    private const int MaxScreenshotBytes = 8 * 1024 * 1024;

    /// <summary>截取已注入运行时 Agent 的应用窗口/控件（参数默认值见各 <c>[Description]</c>）。</summary>
    [McpServerTool]
    [Description("截取已注入 Agent 的 WPF/Avalonia 窗口或控件，返回框架原生 PNG；不要求 CLR 调试会话。只提供原生渲染，错误不重试。同名窗口歧义时拒绝；优先指定 instance 或 processId。PNG 编码为 base64 后达到 2 MB 或指定 filePath 时只落盘；写盘失败不转内联。独立合成的原生子表面可能未被捕获，不保证完整窗口合成。")]
    public static async Task<CallToolResult> Screenshot(
        [Description("截图模式（默认 auto）：auto=有 element 推断 element，否则按 processId/windowTitle/instance 推断 window；window=目标应用窗口；element=目标控件。仅支持 auto/window/element。")] string mode = "auto",
        [Description("目标进程 pid（0=未提供；按 pid 解析已注入运行时 Agent）。")] int processId = 0,
        [Description("窗口标题（默认空；忽略大小写，精确匹配优先）：匹配目标实际窗口。只给标题时先按发现记录的主窗标题定位实例；标题有变化、次级窗或歧义时，请同时指定 processId 或 instance。") ] string windowTitle = "",
        [Description("mode=element 用：控件序号（需先 ui_find，并同时给 frameId）或控件名/AutomationId/Text 子串；名称匹配必须唯一。无 frameId 时按名称实时查找，不信任旧快照；过滤/截断快照不会被当作全局唯一。")] string element = "",
        [Description("ui_find 返回的帧号（0=不校验）：非 0 时元素/窗口节点与输出帧都来自该快照，窗口标题也必须与该快照一致；element 序号必须搭配该帧的快照。")] int frameId = 0,
        [Description("发现及 Agent 调用的总等待秒数（默认 5，范围 0-30）。0 不等待注册；若已发现目标，IPC 最多等 2 秒。每阶段最多发一次请求；不含本地写盘。") ] int timeoutSeconds = 5,
        [Description("非空=落盘到该路径（支持 `%VAR%` 环境变量；相对路径以临时目录 %TEMP%\\DotNetDebuggerMcp\\screenshots 为基准，不写入当前工作目录）；空=仅当图片超过内联阈值时自动落盘。落盘时只回文本+绝对路径，不附图片块；显式落盘失败直接返回错误，不退回内联图片。")] string filePath = "",
        [Description("已注入运行时 Agent 的实例标识（InstanceId 或 pid）；与 processId/windowTitle 同时给出时会校验一致性。")] string instance = "",
        CancellationToken cancellationToken = default)
    {
        try
        {
            var modeInput = (mode ?? "").Trim().ToLowerInvariant();
            if (ValidateMode(modeInput) is { } modeError)
                return TextOnly(WithResult(modeError, AgentOutcome.Rejected));

            var resolvedMode = ResolveMode(modeInput, element, processId, windowTitle, instance);
            if (resolvedMode.Length == 0)
                return TextOnly(WithResult(NoTargetText, AgentOutcome.NotExecuted));
            if (ValidateTarget(resolvedMode, element, processId) is { } targetError)
                return TextOnly(WithResult(targetError, AgentOutcome.Rejected));
            if (frameId < 0)
                return TextOnly(WithResult("frameId 不能为负数。", AgentOutcome.Rejected));
            if (resolvedMode == "element" && frameId == 0 && IsIndexSelector(element))
                return TextOnly(WithResult("element 序号必须同时传 ui_find 返回的 frameId。", AgentOutcome.Rejected));

            var timeoutOutOfRange = timeoutSeconds is < 0 or > 30;
            timeoutSeconds = Math.Clamp(timeoutSeconds, 0, 30);
            cancellationToken.ThrowIfCancellationRequested();

            var start = DateTime.UtcNow;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var ipcBudget = timeoutSeconds == 0 ? 2 : timeoutSeconds;
            budget.CancelAfter(TimeSpan.FromSeconds(ipcBudget));
            var deadline = start.AddSeconds(ipcBudget);
            var (agent, resolveError) = await ResolveAgentAsync(
                processId, windowTitle, instance, start.AddSeconds(timeoutSeconds), budget.Token);
            if (agent is null) return TextOnly(resolveError!);

            var capture = resolvedMode == "window"
                ? await CaptureWindowAsync(agent, windowTitle, frameId, deadline, budget.Token)
                : await CaptureElementAsync(agent, element, windowTitle, frameId, deadline, budget.Token);
            if (capture.Capture is null) return TextOnly(capture.Error!);

            var notes = new List<string>();
            if (timeoutOutOfRange)
                notes.Add($"备注:   timeoutSeconds 超出范围（0-30），已按 {timeoutSeconds} 处理");
            notes.AddRange(capture.Notes);
            return await EmitResultAsync(capture.Capture, resolvedMode, notes, filePath, agent.Pid, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return TextOnly("screenshot 已取消。\n结果: Canceled");
        }
        catch (OperationCanceledException)
        {
            return TextOnly("等待发现运行时 Agent 超时；未发送截图请求。\n结果: NotExecuted");
        }
        catch (AgentException ex)
        {
            return TextOnly(AgentFailureText(ex));
        }
        catch (Exception ex)
        {
            return TextOnly($"截图失败：{ex.Message}\n结果: Failed");
        }
    }

    private const string NoTargetText =
        "未指定截图目标：请提供 element（控件），或 processId/windowTitle/instance（窗口）。"
        + "本工具仅支持已注入 SharpSight 运行时 Agent 的应用，不提供屏幕/桌面截图路径。";

    private sealed record TargetCapture(AgentCapture? Capture, string? Error, IReadOnlyList<string> Notes)
    {
        public static TargetCapture Ok(AgentCapture capture) => new(capture, null, []);

        public static TargetCapture Fail(string error, AgentOutcome outcome = AgentOutcome.Rejected)
            => new(null, WithResult(error, outcome), []);
    }

    private sealed record AgentCapture(
        byte[] Png, int Width, int Height, int OriginX, int OriginY,
        string TargetLine, string Source, int FrameId, string? Limitation, bool? WasAllBlack);

    private sealed record ElementResolution(AgentNode Node, int FrameId);

    /// <summary>mode 合法性（空视为 auto）；非法时返回中文提示。</summary>
    internal static string? ValidateMode(string mode)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        if (m.Length == 0 || m is "auto" or "window" or "element") return null;
        return $"mode 无效：\"{m}\"（可选 auto/window/element）。";
    }

    /// <summary>auto 只推断 window/element（空=没有可推断的目标）；显式 mode 原样返回交入口校验。</summary>
    internal static string ResolveMode(
        string mode, string element, int processId, string windowTitle, string instance)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        if (m.Length > 0 && m != "auto") return m;
        if (!string.IsNullOrWhiteSpace(element)) return "element";
        if (processId > 0 || !string.IsNullOrWhiteSpace(windowTitle) || !string.IsNullOrWhiteSpace(instance))
            return "window";
        return "";
    }

    /// <summary>模式与寻址参数的一致性；不兼容时显式报错，避免静默忽略参数。</summary>
    internal static string? ValidateTarget(string mode, string element, int processId)
    {
        if (processId < 0) return "processId 不能为负数（0=未提供）。";
        if (mode == "window" && !string.IsNullOrWhiteSpace(element))
            return "参数不兼容：element 仅适用于 mode=element（当前 mode=window）；窗口截图请用 processId/windowTitle/instance。";
        if (mode == "element" && string.IsNullOrWhiteSpace(element))
            return "mode=element 需提供 element（控件序号需先 ui_find 并同时给 frameId，或控件名/AutomationId/Text 子串）。";
        return null;
    }

    /// <summary>
    /// 解析已注入 Agent。超时预算只用于等本地发现文件出现注册；
    /// 一旦有结论（含失败）立即返回，不向 Agent 重复发起查询，也不自动重试。
    /// </summary>
    private static async Task<(AgentInstance? Agent, string? Error)> ResolveAgentAsync(
        int processId, string windowTitle, string instance, DateTime deadline, CancellationToken ct)
    {
        var explicitInstance = !string.IsNullOrWhiteSpace(instance);
        var probe = processId > 0
            ? processId.ToString()
            : (explicitInstance ? "" : (windowTitle ?? "").Trim());
        if (probe.Length == 0 && !explicitInstance)
            return (null, WithResult(NoTargetText, AgentOutcome.NotExecuted));

        AgentResolution resolution;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            resolution = AgentUi.Resolve(probe, instance);
            if (resolution.Instance is null && !explicitInstance && processId > 0
                && AgentUi.DebuggerPausedReason(processId) is { } frozen)
                return (null, WithResult(frozen, AgentOutcome.NotExecuted));
            if (resolution.Instance is not null || !CanRetryResolution(resolution)
                || explicitInstance || DateTime.UtcNow >= deadline)
                break;
            // 未显式指定实例且目标尚未注册 Agent：只在本地发现文件上等应用启动/初始化完成。
            var remaining = deadline - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(150) ? remaining : TimeSpan.FromMilliseconds(150), ct);
        }

        if (resolution.Error is { } error)
        {
            var text = explicitInstance
                ? $"{error}\n显式指定 instance 时不会回退到桌面截图，本次未向 Agent 发送任何请求。"
                : error;
            return (null, WithResult(
                text + "\n截图仅支持已注入 SharpSight 运行时 Agent 的应用；本工具不提供屏幕/桌面截图路径。",
                AgentOutcome.NotExecuted));
        }
        if (resolution.Instance is not { } agent)
        {
            var text = explicitInstance
                ? $"{AgentDiscovery.UnknownInjection}（instance=「{instance}」）。"
                : $"未找到匹配的运行时 Agent（processId={processId}、windowTitle=「{windowTitle}」、instance=「{instance}」）。";
            return (null, WithResult(
                text + "截图仅支持已注入 SharpSight 运行时 Agent 的应用；本工具不提供屏幕/桌面截图路径。",
                AgentOutcome.NotExecuted));
        }
        if (processId > 0 && agent.Pid != processId)
        {
            return (null, WithResult(
                $"运行时 Agent instance={agent.InstanceId} 属于 pid={agent.Pid}，与 processId={processId} 不一致。",
                AgentOutcome.NotExecuted));
        }
        if (AgentUi.DebuggerPausedReason(agent) is { } paused)
            return (null, WithResult(paused, AgentOutcome.NotExecuted));
        return (agent, null);
    }

    /// <summary>只有「尚未发现 / 正在初始化」值得在超时内等待；冲突/歧义/初始化失败立即返回。</summary>
    private static bool CanRetryResolution(AgentResolution resolution)
        => resolution.Error is null
           || resolution.Status is AgentDiscoveryStatus.UnknownInjection or AgentDiscoveryStatus.Initializing;

    private static async Task<TargetCapture> CaptureWindowAsync(
        AgentInstance agent, string windowTitle, int frameId, DateTime deadline, CancellationToken ct)
    {
        var requestedTitle = Clean(windowTitle);
        try
        {
            return frameId > 0
                ? await CaptureWindowFromSnapshotAsync(agent, ReadFrame(agent, frameId), requestedTitle, deadline, ct)
                : await CaptureWindowLiveAsync(agent, requestedTitle, deadline, ct);
        }
        catch (AgentException ex)
        {
            return TargetCapture.Fail(AgentFailureText(ex));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return TargetCapture.Fail($"运行时 Agent 截图失败：{ex.Message}", AgentOutcome.Failed);
        }
    }

    /// <summary>显式 frameId：窗口节点与输出帧都来自同一快照，不再另发 find。</summary>
    private static async Task<TargetCapture> CaptureWindowFromSnapshotAsync(
        AgentInstance agent, AgentSnapshot snapshot, string? requestedTitle, DateTime deadline, CancellationToken ct)
    {
        if (snapshot.WindowNodeId == 0)
            return TargetCapture.Fail($"frameId={snapshot.FrameId} 的快照没有窗口根；请重新 ui_find 后选择窗口，或去掉 frameId 按当前窗口查找。");

        if (requestedTitle is not null && !TitleMatches(snapshot.WindowTitle, requestedTitle))
            return TargetCapture.Fail(
                $"frameId 快照的窗口标题「{snapshot.WindowTitle ?? "(未知)"}」与 windowTitle=「{requestedTitle}」不一致；不会改截其他窗口。");

        var shot = await CaptureNodeAsync(agent, snapshot.WindowNodeId, wholeWindow: true, RemainingSeconds(deadline), ct);
        return TargetCapture.Ok(BuildCapture(shot, WindowTargetLine(snapshot.WindowTitle, agent), snapshot.FrameId));
    }

    /// <summary>无 frameId：只发一次 find 取实时窗口根，再截该根。</summary>
    private static async Task<TargetCapture> CaptureWindowLiveAsync(
        AgentInstance agent, string? requestedTitle, DateTime deadline, CancellationToken ct)
    {
        var find = await FindWindowAsync(agent, requestedTitle, RemainingSeconds(deadline), ct);
        AgentRoot? root;
        if (requestedTitle is not null)
        {
            root = SelectWindowRoot(find.Roots, requestedTitle, out var error);
            if (root is null) return TargetCapture.Fail(error);
        }
        else
        {
            root = find.Roots?.FirstOrDefault();
            if (root is not null && root.Kind != "window")
                return TargetCapture.Fail($"运行时 Agent 找到的是非窗口根（{root.Kind}），mode=window 需要应用窗口；请改用 element。");
            if (root is null && find.WindowNodeId == 0)
                return TargetCapture.Fail("运行时 Agent 未找到可截图的窗口（应用没有窗口或窗口尚未就绪）。", AgentOutcome.NotExecuted);
        }

        var nodeId = root?.NodeId ?? find.WindowNodeId;
        var title = root?.Title ?? find.WindowTitle;
        var shot = await CaptureNodeAsync(agent, nodeId, wholeWindow: true, RemainingSeconds(deadline), ct);
        return TargetCapture.Ok(BuildCapture(shot, WindowTargetLine(title, agent), 0));
    }

    private static async Task<TargetCapture> CaptureElementAsync(
        AgentInstance agent, string element, string windowTitle, int frameId, DateTime deadline, CancellationToken ct)
    {
        var requestedTitle = Clean(windowTitle);
        try
        {
            var snapshot = ReadSnapshot(agent, frameId, out var frameError);
            if (frameError is not null) return TargetCapture.Fail(frameError);

            var resolution = frameId > 0
                ? ResolveElementFromSnapshot(snapshot, element, requestedTitle)
                : await ResolveElementLiveAsync(agent, element, requestedTitle, deadline, ct);

            var shot = await CaptureNodeAsync(agent, resolution.Node.Id, wholeWindow: false, RemainingSeconds(deadline), ct);
            var label = string.IsNullOrEmpty(resolution.Node.Name) ? resolution.Node.AutomationId : resolution.Node.Name;
            var targetLine = $"目标:   元素 {resolution.Node.Type} \"{label}\" (pid={agent.Pid}) [运行时 Agent {agent.Framework}]";
            return TargetCapture.Ok(BuildCapture(shot, targetLine, resolution.FrameId));
        }
        catch (AgentException ex)
        {
            return TargetCapture.Fail(AgentFailureText(ex));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return TargetCapture.Fail($"运行时 Agent 截图失败：{ex.Message}", AgentOutcome.Failed);
        }
    }

    /// <summary>frameId/序号定位只使用同一份快照；按名称且无 frameId 时才实时查找。</summary>
    private static ElementResolution ResolveElementFromSnapshot(
        AgentSnapshot? snapshot, string element, string? requestedTitle)
    {
        if (snapshot is null)
            throw new AgentException(
                "element 序号需要该实例上一次 ui_find 的快照；请先 ui_find，或改用控件名/AutomationId。",
                AgentOutcome.Rejected);

        var selector = element.Trim();
        AgentNode node;
        if (int.TryParse(selector, out var index) && index >= 0)
        {
            if (index >= snapshot.Nodes.Count)
                throw new AgentException(
                    $"element 序号 {index} 超出该快照的 {snapshot.Nodes.Count} 条结果；请重新 ui_find。",
                    AgentOutcome.Rejected);
            node = snapshot.Nodes[index];
        }
        else
        {
            if (!snapshot.IsComplete)
                throw new AgentException(
                    "frameId 快照曾按条件过滤或截断，无法按名称确认全局唯一；请用 index+frameId，或去掉 frameId 按名称实时查找。",
                    AgentOutcome.Rejected);
            node = AgentUi.ResolveNode(snapshot, -1, selector, "");
        }

        ValidateSnapshotWindow(snapshot, node, requestedTitle);
        return new ElementResolution(node, snapshot.FrameId);
    }

    /// <summary>
    /// 显式 frameId 下，节点必须属于快照记录的窗口。用节点真实 TopLevel 判断，
    /// 而不是只看快照的 WindowTitle（同一标题也可能有多个窗口）。
    /// </summary>
    private static void ValidateSnapshotWindow(AgentSnapshot snapshot, AgentNode node, string? requestedTitle)
    {
        if (requestedTitle is null) return;
        if (!TitleMatches(snapshot.WindowTitle, requestedTitle))
            throw new AgentException(
                $"frameId 快照的窗口标题「{snapshot.WindowTitle ?? "(未知)"}」与 windowTitle=「{requestedTitle}」不一致；不会改截其他窗口。",
                AgentOutcome.Rejected);
        if (node.TopLevelId == 0 || node.TopLevelId != snapshot.WindowNodeId)
            throw new AgentException(
                $"element 的实际 TopLevel（node={node.TopLevelId}）与 frameId 快照窗口（node={snapshot.WindowNodeId}）不一致；不会改截其他窗口。",
                AgentOutcome.Rejected);
    }

    /// <summary>无 frameId 的名称定位：实时 find 一次，不读取旧快照。</summary>
    private static async Task<ElementResolution> ResolveElementLiveAsync(
        AgentInstance agent, string element, string? requestedTitle, DateTime deadline, CancellationToken ct)
    {
        var selector = element.Trim();
        var find = await FindElementAsync(agent, selector, RemainingSeconds(deadline), ct);
        return new ElementResolution(SelectElementFromFind(find, selector, requestedTitle), 0);
    }

    /// <summary>从一次实时 find 结果中定位唯一控件；窗口归属用节点真实 TopLevel 而不是 find.WindowTitle。</summary>
    internal static AgentNode SelectElementFromFind(AgentFindResult find, string selector, string? requestedTitle)
    {
        if (find.Truncated || find.Total > find.Nodes.Count)
            throw new AgentException(
                $"element=\"{selector}\" 的查找结果被截断，无法确认全局唯一；请改用 index+frameId 或更精确的 AutomationId。",
                AgentOutcome.Rejected);

        IReadOnlyList<AgentNode> candidates = find.Nodes;
        if (requestedTitle is not null)
        {
            var root = SelectWindowRoot(find.Roots, requestedTitle, out var error)
                       ?? throw new AgentException(error, AgentOutcome.Rejected);
            candidates = find.Nodes.Where(n => n.TopLevelId == root.NodeId).ToList();
            if (candidates.Count == 0)
                throw new AgentException(
                    $"窗口「{root.Title}」内未找到 element=\"{selector}\" 对应的控件；可先 ui_find 查看可用控件与 index。",
                    AgentOutcome.Rejected);
        }

        if (candidates.Count == 0)
            throw new AgentException(
                $"未找到 element=\"{selector}\" 对应的控件；可先 ui_find 看可用控件与 index 再截图。",
                AgentOutcome.Rejected);
        if (candidates.Count > 1)
            throw new AgentException(
                $"element=\"{selector}\" 匹配到 {candidates.Count} 个控件（可能跨窗口/Popup）：{DescribeNodes(candidates)}；请改用 index+frameId 或更精确的 AutomationId。",
                AgentOutcome.Rejected);
        return candidates[0];
    }

    /// <summary>从实时窗口根列表中选择窗口；多个同名窗口拒绝，不取第一个。</summary>
    internal static AgentRoot? SelectWindowRoot(IReadOnlyList<AgentRoot>? roots, string requestedTitle, out string error)
    {
        error = "";
        var probe = requestedTitle.Trim();
        var windows = (roots ?? []).Where(r => r.Kind == "window").ToList();
        if (windows.Count == 0)
        {
            error = "运行时 Agent 未报告任何窗口根；无法确认目标窗口，不会改截其他窗口。";
            return null;
        }

        var exact = windows
            .Where(r => string.Equals(r.Title?.Trim(), probe, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1)
        {
            error = AmbiguousWindowText(exact, probe);
            return null;
        }

        var partial = windows.Where(r => TitleMatches(r.Title, probe)).ToList();
        if (partial.Count == 1) return partial[0];
        error = partial.Count == 0
            ? $"未找到标题包含「{probe}」的窗口。当前窗口：{DescribeWindows(windows)}；不会改截其他窗口。"
            : AmbiguousWindowText(partial, probe);
        return null;
    }

    private static string AmbiguousWindowText(IReadOnlyList<AgentRoot> matches, string probe)
        => $"有 {matches.Count} 个窗口标题匹配「{probe}」：{DescribeWindows(matches)}；无法确定要截哪一个，不会自行取第一个，请让窗口标题唯一或改用 element+frameId。";

    private static string DescribeWindows(IEnumerable<AgentRoot> roots)
        => string.Join("；", roots.Select(r =>
            $"「{r.Title ?? "(无标题)"}」{(r.IsActive ? "[活动]" : "")}"));

    private static string DescribeNodes(IReadOnlyList<AgentNode> nodes)
        => string.Join("、", nodes.Take(8).Select(n =>
            $"{n.Type} Name={n.Name} AutoId={n.AutomationId}"));

    private static Task<AgentFindResult> FindWindowAsync(
        AgentInstance agent, string? title, int timeoutSeconds, CancellationToken ct)
    {
        // 有标题时枚举全部根，只把 Roots 当窗口候选（Roots 不受遍历节点 Limit 限制）；
        // 无标题时让 Agent 选主窗口，避免自动挑第一个窗口。
        // Depth=1：只要窗口根与 Roots 候选，不需要遍历整棵树。
        var request = title is null
            ? new AgentFindRequest(null, null, null, null, 1, 1, null)
            : new AgentFindRequest(null, null, null, null, 1, 1, null, AllRoots: true);
        return AgentUi.InvokeAsync<AgentFindResult>(agent, AgentProtocol.MethodFind, request, timeoutSeconds, ct);
    }

    private static Task<AgentFindResult> FindElementAsync(
        AgentInstance agent, string selector, int timeoutSeconds, CancellationToken ct)
        => AgentUi.InvokeAsync<AgentFindResult>(
            agent, AgentProtocol.MethodFind,
            new AgentFindRequest(null, selector, null, null, 500, 0, null, AllRoots: true),
            timeoutSeconds, ct);

    private static Task<AgentScreenshotResult> CaptureNodeAsync(
        AgentInstance agent, int nodeId, bool wholeWindow, int timeoutSeconds, CancellationToken ct)
        => AgentUi.InvokeAsync<AgentScreenshotResult>(
            agent, AgentProtocol.MethodScreenshot,
            new AgentScreenshotRequest(NodeId: nodeId, WholeWindow: wholeWindow, Scale: 1.0, MaxBytes: MaxScreenshotBytes),
            timeoutSeconds, ct);

    private static AgentCapture BuildCapture(AgentScreenshotResult shot, string targetLine, int frameId)
    {
        if (shot.Outcome != AgentOutcome.Completed)
            throw new AgentException($"运行时 Agent 截图未完成（{shot.Outcome}）。", shot.Outcome);
        if (string.IsNullOrWhiteSpace(shot.PngBase64))
            throw new AgentException("运行时 Agent 未返回 PNG 数据。");

        var png = Convert.FromBase64String(shot.PngBase64);
        if (png.Length < 8 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47)
            throw new AgentException("运行时 Agent 返回的数据不是 PNG。");

        var source = $"运行时 Agent 原生渲染（{shot.CoordinateSpace} 坐标系）";
        return new AgentCapture(
            png, shot.PixelWidth, shot.PixelHeight, shot.OriginX, shot.OriginY,
            targetLine, source, frameId, shot.Limitation, shot.WasAllBlack);
    }

    private static AgentSnapshot ReadFrame(AgentInstance agent, int frameId)
    {
        var snapshot = ReadSnapshot(agent, frameId, out var error);
        if (error is not null) throw new AgentException(error, AgentOutcome.Rejected);
        return snapshot!;
    }

    private static AgentSnapshot? ReadSnapshot(AgentInstance agent, int frameId, out string? error)
    {
        error = null;
        AgentUi.TryGetSnapshot(agent.InstanceId, out var snapshot);
        if (frameId == 0) return snapshot;
        if (snapshot is null)
        {
            error = "frameId 需要该实例上一次 ui_find 的快照；请先 ui_find。";
            return null;
        }
        if (snapshot.FrameId != frameId)
        {
            error = $"frameId={frameId} 已过期（当前 {snapshot.FrameId}）；请重新 ui_find/screenshot。";
            return null;
        }
        return snapshot;
    }

    private static bool IsIndexSelector(string element)
        => int.TryParse(element.Trim(), out var index) && index >= 0;

    private static string WindowTargetLine(string? title, AgentInstance agent)
        => $"目标:   窗口 \"{title ?? "(无标题)"}\" (pid={agent.Pid}) [运行时 Agent {agent.Framework}]";

    /// <summary>标题子串匹配（大小写不敏感）；实际标题来自 Agent 本次枚举结果，而非发现文件缓存。</summary>
    internal static bool TitleMatches(string? actual, string requested)
        => !string.IsNullOrWhiteSpace(actual)
           && actual.Contains(requested.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string? Clean(string value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>剩余等待秒数（至少 1，避免 AgentClient 收到 0 后语义不清）。</summary>
    private static int RemainingSeconds(DateTime deadline)
        => Math.Max(1, (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds));

    private static string WithResult(string message, AgentOutcome outcome)
        => message.Contains("\n结果: ", StringComparison.Ordinal) ? message : message + $"\n结果: {outcome}";

    /// <summary>头部组装 + 双轨输出：指定 filePath / 超内联阈值时只落盘，否则内联 PNG；落盘失败一律失败。</summary>
    private static async Task<CallToolResult> EmitResultAsync(
        AgentCapture capture, string mode, IReadOnlyList<string> notes, string filePath, int processId,
        CancellationToken cancellationToken)
    {
        var header = BuildHeader(capture, notes);
        var b64Length = ((long)capture.Png.Length + 2) / 3 * 4;
        var explicitFile = !string.IsNullOrWhiteSpace(filePath);
        if (explicitFile || b64Length >= AppConfig.InlineImageBase64Bytes)
        {
            try
            {
                var full = ResolveScreenshotPath(filePath, mode, processId);
                await WriteScreenshotAsync(full, capture.Png, cancellationToken);
                header.AppendLine($"已落盘: {full}");
                header.AppendLine("---");
                return new CallToolResult
                {
                    Content = [new TextContentBlock { Text = header.ToString() }],
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var reason = explicitFile
                    ? "显式落盘失败不会退回内联图片"
                    : "自动落盘失败（未指定 filePath）";
                return TextOnly($"落盘失败（{ex.Message}）；{reason}。\n结果: Failed");
            }
        }

        header.AppendLine("---");
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = header.ToString() },
                ImageContentBlock.FromBytes(capture.Png, "image/png"),
            ],
        };
    }

    private static async Task WriteScreenshotAsync(string path, byte[] png, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(temporary, png, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static StringBuilder BuildHeader(AgentCapture capture, IReadOnlyList<string> notes)
    {
        var header = new StringBuilder();
        header.AppendLine(capture.TargetLine);
        header.AppendLine($"尺寸:   {capture.Width}x{capture.Height}");
        header.AppendLine($"原点:   ({capture.OriginX},{capture.OriginY})");
        if (capture.FrameId > 0) header.AppendLine($"帧:     {capture.FrameId}");
        header.AppendLine($"来源:   {capture.Source}");
        foreach (var note in notes) header.AppendLine(note);
        header.AppendLine("备注:   截图仅覆盖框架可离屏渲染的内容；原生子表面未捕获，不保证外部合成完整性。");
        if (!string.IsNullOrWhiteSpace(capture.Limitation))
            header.AppendLine($"备注:   {capture.Limitation}");
        if (capture.WasAllBlack == true)
            header.AppendLine("备注:   画面为纯黑（目标可能未渲染）");
        else if (capture.WasAllBlack is null)
            header.AppendLine("备注:   Agent 未提供纯黑检测结果（WasAllBlack=unknown）");
        return header;
    }

    internal static string ResolveScreenshotPath(string filePath, string mode, int processId)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            // 展开 %VAR%（如 %TEMP%\x.png）：否则会生成名为 "%TEMP%" 的字面目录。
            filePath = Environment.ExpandEnvironmentVariables(filePath);
            // 相对路径以截图根目录（临时目录）为基准，绝不按进程工作目录解析。
            var full = Path.IsPathRooted(filePath)
                ? Path.GetFullPath(filePath)
                : Path.GetFullPath(Path.Combine(AppConfig.ScreenshotsDir, filePath));
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            return full;
        }

        Directory.CreateDirectory(AppConfig.ScreenshotsDir);
        var pidSegment = processId > 0 ? $"-{processId}" : "";
        var name = $"screenshot-{DateTime.Now:yyyyMMdd-HHmmssfff}-{mode}{pidSegment}.png";
        return Path.Combine(AppConfig.ScreenshotsDir, name);
    }

    /// <summary>Agent 失败文本：保留 Outcome/RequestId；OutcomeUnknown 明确要求先查状态不要重试。</summary>
    private static string AgentFailureText(AgentException ex)
        => Formatting.AgentFailureText.Format(ex, "未取得可信截图结果；请先检查目标状态与连接。");

    private static CallToolResult TextOnly(string text)
        => new() { Content = [new TextContentBlock { Text = text }] };
}
