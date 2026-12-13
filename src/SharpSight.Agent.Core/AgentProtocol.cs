using System.Text.Json;
using System.Text.Json.Serialization;

namespace SharpSight.Agent.Core;

/// <summary>协议版本与方法名。版本不一致时客户端拒绝连接，避免新旧 Agent 混用。</summary>
public static class AgentProtocol
{
    /// <summary>
    /// v7：日志记录包含原始模板和类型化参数，绑定结果仅保留实际观察证据。
    /// </summary>
    public const int Version = 7;

    public const string PipePrefix = "sharpsight.agent.";
    public const string InstanceSchema = "sharpsight-agent-instance/2";

    public const int MaxRequestBytes = 1024 * 1024;          // 1 MB
    public const int MaxResponseBytes = 16 * 1024 * 1024;    // 16 MB（截图 base64）
    public const int HandshakeTimeoutMs = 3000;
    public const int MaxScreenshotSidePixels = 8192;
    public const long MaxScreenshotPixels = 20_000_000;

    /// <summary>
    /// 请求/取消 Id 的长度上限（正常调用只会用 32 字符 GUID）。去重表与活动表按 Id 建键，
    /// 不设上限时单个超长 Id 就能让有界完成表驻留数百 MiB。
    /// </summary>
    public const int MaxRequestIdChars = 128;
    public const int MaxDiagnosticPropertyChars = 256;
    public const int MaxDiagnosticPathChars = 256;
    public const int MinPropertyWatchMilliseconds = 100;
    public const int MaxPropertyWatchMilliseconds = 15000;
    public const int MaxPropertyChangeSamples = 100;
    public const int BindingErrorCapacity = 256;
    public const int DefaultBindingErrorResults = 25;
    public const int MaxBindingErrorResults = 100;

    public const string MethodFind = "find";
    public const string MethodAction = "action";
    public const string MethodInput = "input";
    public const string MethodGet = "get";
    public const string MethodScreenshot = "screenshot";
    public const string MethodHitTest = "hit-test";
    public const string MethodWheelEvent = "wheel-event";
    public const string MethodBindingInspect = "binding-inspect";
    public const string MethodBindingUpdate = "binding-update";
    public const string MethodPropertyWatch = "property-watch";
    public const string MethodBindingErrors = "binding-errors";
    public const string MethodDataContext = "data-context";
    public const string MethodVisualLayout = "visual-layout";
    public const string MethodVisualProperty = "visual-property";
    public const string MethodVisualAppearance = "visual-appearance";
    public const string MethodVisualResource = "visual-resource";
    public const string MethodObjectInspect = "object-inspect";
    public const string MethodObjectRead = "object-read";
    public const string MethodObjectWatch = "object-watch";
    public const string MethodCommandInspect = "command-inspect";
    public const string MethodCommandExecute = "command-execute";
    public const string MethodCancel = "cancel";
    public const string MethodWaitSample = "wait-sample";
}

/// <summary>请求/响应生命周期。Started 只出现在中间响应，客户端不直接暴露给工具层。</summary>
public enum AgentOutcome
{
    /// <summary>操作已同步完成，且可读取到目标状态。</summary>
    Completed,
    /// <summary>操作已派发（事件/命令/异步业务），业务完成需另行验证。</summary>
    Dispatched,
    /// <summary>当前框架/控件不支持该操作，未执行。</summary>
    Unsupported,
    /// <summary>前置条件不满足（禁用/只读/不可见/参数冲突），未执行。</summary>
    Rejected,
    /// <summary>执行过程中失败。</summary>
    Failed,
    /// <summary>客户端超时/断线，无法确认是否已执行或结果。</summary>
    OutcomeUnknown,
    /// <summary>请求未开始执行（排队期间过期/取消/客户端断开）。</summary>
    NotExecuted,
    /// <summary>请求在排队期间超过绝对截止时间。</summary>
    Expired,
    /// <summary>请求被显式取消。</summary>
    Canceled,
    /// <summary>服务端已开始执行（中间响应，仅用于区分超时语义）。</summary>
    Started,
}

/// <summary>
/// 客户端调用失败发生的阶段（仅本地分类，不上线协议、不影响版本号）。
/// 用于把连接类失败（暂不可达、未执行）与已证实的目标失效、请求已开始的结果未知区分开。
/// </summary>
public enum AgentCallStage
{
    /// <summary>未标注阶段（历史构造点或本地错误）。</summary>
    None,
    /// <summary>建立管道连接阶段：请求未发送，未执行。</summary>
    Connect,
    /// <summary>握手阶段（拒绝/关闭/超时）：请求未发送，未执行。</summary>
    Handshake,
    /// <summary>握手返回的实例与发现记录不一致：发现记录已失效（已证实的目标失效）。</summary>
    Identity,
    /// <summary>请求行已开始发送或已进入执行：结果未知。</summary>
    Request,
}

public enum AgentTreeKind
{
    Visual,
    Logical,
    Semantic,
}

/// <summary>发现文件中的目标实例。InstanceId 是跨 PID 复用的稳定身份；Token 只用于本机命名管道握手。</summary>
public sealed record AgentInstance
{
    public required string Schema { get; init; }
    public required string InstanceId { get; init; }
    public required int Pid { get; init; }
    public required string ProcessName { get; init; }
    public required DateTimeOffset ProcessStartedUtc { get; init; }
    public required string PipeName { get; init; }
    public required string Token { get; init; }
    public required string Framework { get; init; }
    public required string FrameworkVersion { get; init; }
    public required string AgentVersion { get; init; }
    public string? MainWindowTitle { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }

    /// <summary>发现记录中的版本不能代替连接时的协议握手校验。</summary>
    public int ProtocolVersion { get; init; }

    [JsonIgnore]
    public string DisplayName => $"{ProcessName} (pid={Pid}, {Framework} {FrameworkVersion}, instance={InstanceId})";
}

/// <summary>握手请求：客户端出示发现文件中的 token。</summary>
public sealed record AgentHello(string Token, int ProtocolVersion);

/// <summary>握手响应。失败时 Error 为中文原因。</summary>
public sealed record AgentHelloResult(bool Ok, string? Error, AgentInstance? Instance);

/// <summary>管线上的一行请求。Id 由客户端生成，用于把 started/最终响应与请求关联。</summary>
public sealed record AgentWireRequest(
    string Id,
    string Method,
    JsonElement? Params,
    long DeadlineUtcTicks);

/// <summary>管线上的一行响应。Started 为中间响应；最终响应 Status 为其他生命周期状态。</summary>
public sealed record AgentWireResponse(
    string? Id,
    bool Ok,
    AgentOutcome Status,
    JsonElement? Result,
    string? Error);

public sealed record AgentRect(double X, double Y, double Width, double Height);

public sealed record AgentRoot(
    int NodeId,
    string Kind,
    string Type,
    string? Title,
    bool IsActive);

public sealed record AgentNode(
    int Id,
    string Type,
    string? FullType,
    string? Name,
    string? AutomationName,
    string? AutomationId,
    string? Text,
    bool IsEnabled,
    bool IsVisible,
    bool IsFocused,
    bool IsTemplatePart,
    AgentRect? Bounds,
    string? Patterns,
    string? DataContextType,
    IReadOnlyList<string>? Commands,
    int? ParentId = null,
    int Depth = 0,
    int RootId = 0,
    int TopLevelId = 0,
    AgentTreeKind Tree = AgentTreeKind.Visual);

public sealed record AgentFindRequest(
    string? Title,
    string? Text,
    string? Type,
    string? AutomationId,
    int Limit,
    int Depth,
    int? ScopeNodeId,
    AgentTreeKind Tree = AgentTreeKind.Visual,
    bool AllRoots = false,
    int? RootNodeId = null);

public sealed record AgentFindResult(
    int WindowNodeId,
    string? WindowTitle,
    int Total,
    bool Truncated,
    IReadOnlyList<AgentNode> Nodes,
    IReadOnlyList<AgentRoot>? Roots = null);

public sealed record AgentActionRequest(
    int NodeId,
    string Verb,
    string? Direction,
    int Lines,
    string? WindowState,
    string? CommandName,
    bool AllowForegroundChange = false);

public sealed record AgentActionResult(
    string Message,
    string Mechanism,
    string? State,
    AgentOutcome Outcome = AgentOutcome.Completed,
    string? Stage = null);

public sealed record AgentInputRequest(int NodeId, string Value, bool Commit);

public sealed record AgentInputResult(
    string Message,
    bool Committed,
    string? BindingPath,
    IReadOnlyList<string>? ValidationErrors,
    AgentOutcome Outcome = AgentOutcome.Completed);

internal sealed record AgentCancelRequest(string Id);

public sealed record AgentGetRequest(int NodeId, string What);

public sealed record AgentHitTestRequest(int NodeId, double X, double Y, string Space);

public sealed record AgentHitTestResult(
    int RootNodeId, double RootX, double RootY, int? HitNodeId,
    string? HitType, string? HitName, string? HitAutomationId);

public sealed record AgentWheelEventRequest(AgentHitTestRequest Anchor, int ExpectedHitNodeId, double DeltaX, double DeltaY)
{
    public static bool IsValidDelta(double x, double y)
        => double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) <= 100 && Math.Abs(y) <= 100 && (x != 0 || y != 0);
}

public sealed record AgentWheelEventResult(int RootNodeId, int? HitNodeId, AgentOutcome Outcome);

public sealed record AgentGetResult(
    string Value,
    string? Detail,
    AgentOutcome Outcome = AgentOutcome.Completed);

public sealed record AgentScreenshotRequest(
    int? NodeId,
    bool WholeWindow,
    double Scale,
    int MaxBytes);

public sealed record AgentScreenshotResult(
    string PngBase64,
    int PixelWidth,
    int PixelHeight,
    double Scale,
    string? Limitation,
    AgentOutcome Outcome = AgentOutcome.Completed,
    string CoordinateSpace = "window",
    int OriginX = 0,
    int OriginY = 0,
    bool? WasAllBlack = null);

/// <summary>Agent 向 host 声明的框架与能力（写入发现文件）。</summary>
public sealed record AgentCapabilities(
    string Framework,
    string FrameworkVersion,
    string AgentVersion,
    IReadOnlyList<string> Features)
{
    public static readonly IReadOnlyList<string> StandardFeatures =
    [
        "tree-visual", "tree-logical", "tree-semantic", "find", "action", "input", "get",
        "screenshot", "binding", "command", "routed-input", "native-render", "deadline-cancel",
    ];
}

public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Deserialize<T>(string json)
        => JsonSerializer.Deserialize<T>(json, Options)
           ?? throw new AgentException("协议消息为空或无法解析。");

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    public static T FromElement<T>(JsonElement element) => element.Deserialize<T>(Options)
        ?? throw new AgentException("协议参数为空或无法解析。");
}

/// <summary>Agent 侧的中文错误；服务端会把它转成响应里的 Error 文本。</summary>
public class AgentException : Exception
{
    public AgentException(string message, AgentOutcome outcome = AgentOutcome.Failed) : base(message)
        => Outcome = outcome;

    public AgentOutcome Outcome { get; }
}

/// <summary>客户端侧调用错误，携带生命周期状态（尤其 OutcomeUnknown / NotExecuted）。</summary>
public sealed class AgentCallException : AgentException
{
    public AgentCallException(string message, AgentOutcome outcome, string? requestId = null,
        AgentCallStage stage = AgentCallStage.None) : base(message, outcome)
    {
        RequestId = requestId;
        Stage = stage;
    }

    /// <summary>关联的请求 Id；握手前失败时为 null。用于把结果未知的调用闭环到服务端日志。</summary>
    public string? RequestId { get; }

    /// <summary>失败发生的阶段；连接/握手=未执行的暂不可达，Identity=发现记录已失效，Request=结果未知。</summary>
    public AgentCallStage Stage { get; }
}

/// <summary>目标在 UI 队列/执行阶段因前置条件拒绝；服务端映射为 Rejected/Unsupported。</summary>
public sealed class AgentOperationException : AgentException
{
    public AgentOperationException(AgentOutcome outcome, string message) : base(message, outcome)
    {
    }
}
