namespace SharpSight.Agent.Core;

public sealed partial class AgentServer
{
    private readonly object _bindingErrorsGate = new();
    private IAgentBindingErrorCollector? _startedBindingErrors;

    private async Task<(object? Result, AgentOutcome Status)> ReadBindingErrorsAsync(
        AgentBindingErrorRequest request, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        if (request.Action is not ("query" or "start" or "stop"))
            throw new AgentOperationException(AgentOutcome.Rejected, "action 必须为 query、start 或 stop。");

        var hasFilters = request.NodeId is not null || !string.IsNullOrEmpty(request.Property)
            || !string.IsNullOrEmpty(request.TargetType) || request.SinceUtc is not null || request.After != 0
            || request.Limit != AgentProtocol.DefaultBindingErrorResults;
        if (request.Action != "query" && hasFilters)
            throw new AgentOperationException(AgentOutcome.Rejected, "筛选、游标和单页条数只用于 query。");

        if (request.Action == "start")
            return await RunAsync(() => ReadBindingErrors(request, cancellationToken), deadlineUtc, cancellationToken)
                .ConfigureAwait(false);
        return (ReadBindingErrors(request, cancellationToken), AgentOutcome.Completed);
    }

    private AgentBindingErrorResult ReadBindingErrors(AgentBindingErrorRequest request, CancellationToken cancellationToken)
    {
        lock (_bindingErrorsGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
                throw new AgentOperationException(AgentOutcome.NotExecuted, "请求已取消或 Agent 正在停止。");

            try
            {
                var collector = _target.BindingErrors ?? throw new AgentOperationException(
                    AgentOutcome.Unsupported, "当前 Agent 不支持持续绑定错误采集。");
                if (request.Action == "start")
                {
                    _startedBindingErrors = collector;
                    collector.Start();
                }
                else if (request.Action == "stop")
                {
                    collector.Stop();
                    _startedBindingErrors = null;
                }
                return collector.History.Query(request, _instance.Framework, _instanceId, collector.GetState());
            }
            catch (AgentOperationException) { throw; }
            catch (Exception ex)
            {
                Log("binding error collection: " + ex.GetType().Name);
                throw new AgentOperationException(AgentOutcome.Failed, "绑定错误采集通道执行失败，请检查采集状态。");
            }
        }
    }

    private void StopBindingErrorCollection()
    {
        lock (_bindingErrorsGate)
        {
            try { _startedBindingErrors?.Stop(); }
            catch (Exception ex) { Log("binding error collection shutdown: " + ex.GetType().Name); }
            finally { _startedBindingErrors = null; }
        }
    }
}
