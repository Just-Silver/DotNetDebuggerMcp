namespace SharpSight.Agent.Core;

public sealed partial class AgentServer
{
    private readonly object _runtimeLogsGate = new();
    private IAgentRuntimeLogCollector? _startedRuntimeLogs;

    private async Task<(object? Result, AgentOutcome Status)> ReadRuntimeLogsAsync(
        AgentRuntimeLogRequest request, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        if (request.Action is not ("query" or "start" or "stop"))
            throw new AgentOperationException(AgentOutcome.Rejected, "action 必须为 query、start 或 stop。");

        var hasFilters = request.SinceUtc is not null || request.After != 0
            || request.Limit != AgentRuntimeLogProtocol.DefaultResults
            || !string.IsNullOrEmpty(request.Level) || !string.IsNullOrEmpty(request.Category)
            || !string.IsNullOrEmpty(request.Source) || !string.IsNullOrEmpty(request.Text);
        if (request.Action != "query" && hasFilters)
            throw new AgentOperationException(AgentOutcome.Rejected, "筛选、游标和单页条数只用于 query。");

        if (request.Action == "start")
            return await RunAsync(() => ReadRuntimeLogs(request, cancellationToken), deadlineUtc, cancellationToken)
                .ConfigureAwait(false);
        return (ReadRuntimeLogs(request, cancellationToken), AgentOutcome.Completed);
    }

    private AgentRuntimeLogResult ReadRuntimeLogs(AgentRuntimeLogRequest request, CancellationToken cancellationToken)
    {
        lock (_runtimeLogsGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
                throw new AgentOperationException(AgentOutcome.NotExecuted, "请求已取消或 Agent 正在停止。");

            try
            {
                var collector = _target.RuntimeLogs ?? throw new AgentOperationException(
                    AgentOutcome.Unsupported, "当前 Agent 不支持运行时日志采集。");
                if (request.Action == "start")
                {
                    _startedRuntimeLogs = collector;
                    collector.Start();
                }
                else if (request.Action == "stop")
                {
                    collector.Stop();
                    _startedRuntimeLogs = null;
                }
                return collector.History.Query(request, _instance.Framework, _instanceId, collector.GetState());
            }
            catch (AgentOperationException) { throw; }
            catch (Exception ex)
            {
                Log("runtime log collection: " + ex.GetType().Name);
                throw new AgentOperationException(AgentOutcome.Failed, "运行时日志采集通道执行失败，请检查采集状态。");
            }
        }
    }

    private void StopRuntimeLogCollection()
    {
        lock (_runtimeLogsGate)
        {
            try { _startedRuntimeLogs?.Stop(); }
            catch (Exception ex) { Log("runtime log collection shutdown: " + ex.GetType().Name); }
            finally { _startedRuntimeLogs = null; }
        }
    }
}
