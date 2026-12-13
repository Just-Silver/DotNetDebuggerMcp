using System.Collections.Specialized;
using System.ComponentModel;

namespace SharpSight.Agent.Core;

/// <summary>
/// object-watch 结果：复用 Phase 01 观察生命周期（名额、退订失败所有权、截止），
/// 在其上扩展对象域证据——通知线程、属性名与集合动作/条数/索引。
/// </summary>
public sealed record AgentObjectWatchResult(
    string Kind, string? Reference, int? NodeId, string Property,
    DateTimeOffset Started, DateTimeOffset Ended, string StopReason,
    AgentDiagnosticValue Initial, AgentDiagnosticValue Current, int Total,
    IReadOnlyList<AgentObjectWatchChange> Changes, string Cleanup = "Removed");

/// <summary>
/// 一次观察到的变化。旧/新值只在事件真实携带证据时给出（业务 INPC/INCC 不带值即为 null）；
/// <see cref="Property"/> 为空表示「全部属性变化」。
/// </summary>
public sealed record AgentObjectWatchChange(
    DateTimeOffset At, int ThreadId, string? ThreadName, string Property,
    AgentDiagnosticValue? OldValue, AgentDiagnosticValue? NewValue,
    string? CollectionAction = null, int? CollectionCount = null, int? CollectionIndex = null);

public sealed partial class AgentServer
{
    private const string KindProperty = "property";
    private const string KindCollection = "collection";
    private const string KindDataContext = "datacontext";

    private async Task<(object? Result, AgentOutcome Status)> WatchRuntimeObjectAsync(
        AgentObjectWatchRequest request, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        ValidateObjectWatch(request);
        var key = BuildObjectWatchKey(request);
        var (observation, reason, cleanup) = await RunObservationAsync(key, request.DurationMilliseconds,
            (state, ct) => BeginObservation(
                state => request.NodeId is { } nodeId
                    ? RuntimeTarget.StartDataContextObservation(nodeId)
                    : SubscribeObjectObservation(request, state),
                key, state, ct),
            deadlineUtc, cancellationToken).ConfigureAwait(false);
        return (observation.ObjectResult(request, reason, cleanup), AgentOutcome.Completed);
    }

    private static void ValidateObjectWatch(AgentObjectWatchRequest request)
    {
        if ((request.NodeId is > 0) == !string.IsNullOrEmpty(request.Reference)
            || request.NodeId is <= 0
            || request.NodeId is null && string.IsNullOrEmpty(request.Reference))
            throw new AgentOperationException(AgentOutcome.Rejected, "请提供一个控件节点或一个对象引用。");
        if (request.Kind is not (KindProperty or KindCollection or KindDataContext))
            throw new AgentOperationException(AgentOutcome.Rejected, "kind 必须为 property、collection 或 datacontext。");
        if (request.NodeId is not null && request.Kind != KindDataContext)
            throw new AgentOperationException(AgentOutcome.Rejected, "控件节点观察的 kind 必须为 datacontext。");
        if (request.Reference is not null && request.Kind == KindDataContext)
            throw new AgentOperationException(AgentOutcome.Rejected, "对象引用观察的 kind 必须为 property 或 collection。");
        if (request.DurationMilliseconds is < AgentProtocol.MinPropertyWatchMilliseconds
            or > AgentProtocol.MaxPropertyWatchMilliseconds)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"观察时长必须在 {AgentProtocol.MinPropertyWatchMilliseconds}–{AgentProtocol.MaxPropertyWatchMilliseconds} 毫秒内。");
        if (request.Property?.Length > AgentProtocol.MaxDiagnosticPropertyChars)
            throw new AgentOperationException(AgentOutcome.Rejected,
                $"属性名长度不能超过 {AgentProtocol.MaxDiagnosticPropertyChars} 个字符。");
        if (request.Property is not null && request.Kind is KindCollection or KindDataContext)
            throw new AgentOperationException(AgentOutcome.Rejected,
                request.Kind == KindCollection ? "集合观察不支持属性过滤。" : "datacontext 观察不支持属性过滤。");
    }

    /// <summary>槽键带域：node 域用节点号，object 域用「引用+kind」（kind 是键尾段，保证拆分唯一）。</summary>
    private SlotKey BuildObjectWatchKey(AgentObjectWatchRequest request)
        => request.NodeId is { } nodeId
            ? new SlotKey(_instanceId, SlotDomainNode, nodeId, "")
            : new SlotKey(_instanceId, SlotDomainObject, 0,
                request.Reference! + SlotKeySeparator + request.Kind);

    private AgentPropertyObservation SubscribeObjectObservation(AgentObjectWatchRequest request, ObservationStart state)
    {
        var source = ObjectRegistry.Resolve(request.Reference!);
        if (request.Kind == KindCollection)
        {
            if (source is not INotifyCollectionChanged collection)
                throw new AgentOperationException(AgentOutcome.Rejected,
                    "该对象未实现 INotifyCollectionChanged，无法观察集合变化。");
            var collectionObservation = new AgentPropertyObservation(0, "", AgentDiagnosticValues.Unknown);
            HandOverOrThrow(state, collectionObservation, SubscribeCollectionChanges(collection, collectionObservation));
            return collectionObservation;
        }
        if (source is not INotifyPropertyChanged properties)
            throw new AgentOperationException(AgentOutcome.Rejected,
                "该对象未实现 INotifyPropertyChanged，无法观察属性变化。");
        var filter = request.Property ?? "";
        var propertyObservation = new AgentPropertyObservation(0, filter, AgentDiagnosticValues.Unknown);
        HandOverOrThrow(state, propertyObservation, SubscribePropertyChanges(properties, filter, propertyObservation));
        return propertyObservation;
    }

    /// <summary>
    /// attach 失败时按所有权处置：所有权未知（add 抛错且回滚 remove 也抛错）时把原退订责任
    /// （同一 handler + 弱源）交接回 <paramref name="state"/>，由收尾退订 → held 单飞重试完成真实退订；
    /// 已确认无订阅的干净失败不交接，名额按「无订阅」立即归还。
    /// </summary>
    private static void HandOverOrThrow(ObservationStart state, AgentPropertyObservation observation,
        AttachOutcome outcome)
    {
        if (outcome.Failure is null) return;
        if (outcome.HandOverOwnership)
            state.Observation = observation;
        throw new AgentOperationException(AgentOutcome.Failed, outcome.Failure);
    }

    /// <summary>
    /// 订阅业务属性变化：回调在通知线程就地复制事件字段，不读业务 Getter；
    /// 事件不携带旧/新值，按无证据记录。
    /// 退订所有权在 attach **之前**登记——任何 attach 失败分支都可能需要把它交接回名额机制；
    /// 闭包按职责分置：持久闭包（handler/清理）所在作用域不出现 source 局部变量，
    /// 否则共享显示类会经强引用把业务对象钉在观察上。
    /// </summary>
    private AttachOutcome SubscribePropertyChanges(INotifyPropertyChanged source, string filter,
        AgentPropertyObservation observation)
    {
        var handler = CreatePropertyHandler(filter, observation);
        observation.SetCleanup(CreatePropertyCleanup(
            new WeakReference<INotifyPropertyChanged>(source), handler));
        return AttachPropertyHandler(source, handler);
    }

    private static PropertyChangedEventHandler CreatePropertyHandler(string filter,
        AgentPropertyObservation observation)
    {
        var weakObservation = new WeakReference<AgentPropertyObservation>(observation);
        return (_, args) =>
        {
            var name = args.PropertyName ?? "";
            if (filter.Length > 0 && name.Length > 0 && name != filter) return;
            if (weakObservation.TryGetTarget(out var target))
                target.RecordPropertyChange(name);
        };
    }

    private static Action CreatePropertyCleanup(WeakReference<INotifyPropertyChanged> weakSource,
        PropertyChangedEventHandler handler)
        => () =>
        {
            // 源已回收时订阅随之消失，视为确认完成；退订经 UI 线程投递执行。
            if (weakSource.TryGetTarget(out var current))
                current.PropertyChanged -= handler;
        };

    private AttachOutcome AttachPropertyHandler(INotifyPropertyChanged source, PropertyChangedEventHandler handler)
        => AttachOrRollback(
            () => source.PropertyChanged += handler,
            () => source.PropertyChanged -= handler);

    /// <summary>
    /// 订阅业务集合变化：只记录事件自带的动作、条数与索引，不触碰集合条目；
    /// 退订所有权先于 attach 登记、失败按所有权交接（见 <see cref="SubscribePropertyChanges"/>）。
    /// </summary>
    private AttachOutcome SubscribeCollectionChanges(INotifyCollectionChanged source,
        AgentPropertyObservation observation)
    {
        var handler = CreateCollectionHandler(observation);
        observation.SetCleanup(CreateCollectionCleanup(
            new WeakReference<INotifyCollectionChanged>(source), handler));
        return AttachCollectionHandler(source, handler);
    }

    private static NotifyCollectionChangedEventHandler CreateCollectionHandler(
        AgentPropertyObservation observation)
    {
        var weakObservation = new WeakReference<AgentPropertyObservation>(observation);
        return (_, args) =>
        {
            var action = args.Action.ToString();
            var count = args.NewItems?.Count ?? args.OldItems?.Count;
            int? index = args.NewStartingIndex >= 0 ? args.NewStartingIndex
                : args.OldStartingIndex >= 0 ? args.OldStartingIndex : null;
            if (weakObservation.TryGetTarget(out var target))
                target.RecordCollectionChange(action, count, index);
        };
    }

    private static Action CreateCollectionCleanup(WeakReference<INotifyCollectionChanged> weakSource,
        NotifyCollectionChangedEventHandler handler)
        => () =>
        {
            if (weakSource.TryGetTarget(out var current))
                current.CollectionChanged -= handler;
        };

    private AttachOutcome AttachCollectionHandler(INotifyCollectionChanged source,
        NotifyCollectionChangedEventHandler handler)
        => AttachOrRollback(
            () => source.CollectionChanged += handler,
            () => source.CollectionChanged -= handler);

    /// <summary>
    /// attach 抛错后尽力撤销（覆盖「先挂后抛」的自定义事件访问器）：
    /// 撤销成功 = 已确认无订阅（干净失败，名额可按无订阅归还）；
    /// 撤销也失败 = 真实订阅所有权未知，必须交接退订责任，不得把名额当「无订阅」释放——
    /// 否则重复请求会在活业务对象上累积弱闭包 handler，绕过共享额度与有界约束。
    /// </summary>
    private AttachOutcome AttachOrRollback(Action attach, Action detach)
    {
        try
        {
            attach();
            return default;
        }
        catch (Exception attachFailure)
        {
            try
            {
                detach();
                return new(false, $"建立观察订阅失败（{attachFailure.GetType().Name}）。");
            }
            catch (Exception detachFailure)
            {
                Log("object watch ownership unknown: " + detachFailure.GetType().Name);
                return new(true,
                    $"建立观察订阅失败（{attachFailure.GetType().Name}）。订阅状态未确认（{detachFailure.GetType().Name}）。");
            }
        }
    }

    /// <summary>attach 结果：Failure 非空表示建立失败；HandOverOwnership 表示订阅所有权未知，须交接退订责任。</summary>
    private readonly record struct AttachOutcome(bool HandOverOwnership, string? Failure);
}
