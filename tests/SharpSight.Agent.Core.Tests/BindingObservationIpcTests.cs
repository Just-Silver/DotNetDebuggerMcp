using System.IO.Pipes;
using System.Text;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class BindingObservationIpcTests
{
    [Fact]
    public async Task LongObservationQueuesSamePipeReadAndAllowsOtherPipeAndCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            await using var pipe = new NamedPipeClientStream(".", server.Instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(3000, token);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(AgentJson.Serialize(new AgentHello(server.Instance.Token, AgentProtocol.Version)));
            Assert.True(AgentJson.Deserialize<AgentHelloResult>(Assert.IsType<string>(await reader.ReadLineAsync(token))).Ok);

            Task Send(string id, string method, object args) => writer.WriteLineAsync(AgentJson.Serialize(
                new AgentWireRequest(id, method, AgentJson.ToElement(args), DateTime.UtcNow.AddSeconds(15).Ticks)));
            async Task<AgentWireResponse> Read() => AgentJson.Deserialize<AgentWireResponse>(Assert.IsType<string>(
                await reader.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token)));

            await Send("watch", AgentProtocol.MethodPropertyWatch, new AgentPropertyWatchRequest(7, "Text", 15000));
            Assert.Equal(AgentOutcome.Started, (await Read()).Status);
            await target.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);

            await Send("queued", AgentProtocol.MethodGet, new AgentGetRequest(7, "queued-probe"));
            await Send("", AgentProtocol.MethodGet, new AgentGetRequest(7, "reader-barrier"));
            Assert.Equal(AgentOutcome.Rejected, (await Read()).Status);
            var independent = await AgentClient.InvokeAsync<AgentGetResult>(server.Instance,
                AgentProtocol.MethodGet, new AgentGetRequest(7, "independent-probe"), 3, token);
            Assert.Equal("independent-probe", independent.Value);
            Assert.Equal(0, Volatile.Read(ref target.QueuedReads));
            Assert.Equal(1, target.ActiveCount);

            await Send("cancel", AgentProtocol.MethodCancel, new { id = "watch" });
            var responses = new[] { await Read(), await Read(), await Read(), await Read() };
            Assert.Equal(AgentOutcome.Completed, Assert.Single(responses, r => r.Id == "cancel").Status);
            Assert.Equal(AgentOutcome.OutcomeUnknown, Assert.Single(responses, r => r.Id == "watch").Status);
            Assert.Equal(new[] { AgentOutcome.Started, AgentOutcome.Completed },
                responses.Where(r => r.Id == "queued").Select(r => r.Status));
            Assert.Equal(1, target.QueuedReads);
            Assert.Equal(0, target.ActiveCount);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
            TestContext.Current.TestOutputHelper?.WriteLine("watch established → same-pipe read queued → independent read completed → cancel acknowledged → watch released → same-pipe read completed");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ObservationRecordsChangesWhileAnotherRequestUsesTheSameInstance()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(6));
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, cancellation.Token);
            var observe = AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, "property-watch",
                new AgentPropertyWatchRequest(7, "Text", 2000), 5, cancellation.Token);
            var started = await Task.WhenAny(observe, target.Started.Task).WaitAsync(cancellation.Token);
            if (started == observe) await observe;

            var result = await AgentClient.InvokeAsync<AgentGetResult>(server.Instance, "get",
                new AgentGetRequest(7, "value"), 5, cancellation.Token);
            var observation = await observe;

            Assert.Equal("Bob", result.Value);
            Assert.Equal("Alice", observation.Initial.Value);
            Assert.Equal("Bob", observation.Current.Value);
            var change = Assert.Single(observation.Changes);
            Assert.Equal("Alice", change.OldValue.Value);
            Assert.Equal("Bob", change.NewValue.Value);
            Assert.Equal("Unknown", change.Origin);
            Assert.Equal("Detached", observation.StopReason);
            Assert.True(target.Released);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CancellingObservationReleasesItsSubscriptionAndRejectsDuplicatesDuringObservation()
    {
        var testToken = TestContext.Current.CancellationToken;
        using var observationToken = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, testToken);
            var request = new AgentPropertyWatchRequest(7, "Text", 5000);
            var observe = AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, "property-watch",
                request, 7, observationToken.Token);
            var started = await Task.WhenAny(observe, target.Started.Task).WaitAsync(TimeSpan.FromSeconds(4), testToken);
            if (started == observe) await observe;

            var duplicate = await Assert.ThrowsAsync<AgentCallException>(() => AgentClient.InvokeAsync<AgentPropertyWatchResult>(
                server.Instance, "property-watch", request, 3, testToken));
            Assert.Equal(AgentOutcome.Rejected, duplicate.Outcome);

            await observationToken.CancelAsync();
            var cancelled = await Assert.ThrowsAsync<AgentCallException>(() => observe);
            Assert.Equal(AgentOutcome.OutcomeUnknown, cancelled.Outcome);
            await target.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(4), testToken);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task StoppingAgentEndsAnActiveObservationAndReleasesItsSubscription()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var request = new AgentPropertyWatchRequest(7, "Text", 10000);
            var observe = AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, "property-watch",
                request, 13, token);
            var started = await Task.WhenAny(observe, target.Started.Task).WaitAsync(TimeSpan.FromSeconds(4), token);
            if (started == observe) await observe;

            await server.DisposeAsync();

            await target.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
            var interruption = await Assert.ThrowsAsync<AgentCallException>(() => observe);
            Assert.Equal(AgentOutcome.OutcomeUnknown, interruption.Outcome);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task DisconnectWithoutCancellationMessageReleasesSubscription()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            await using (var pipe = new NamedPipeClientStream(".", server.Instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(3000, token);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync(AgentJson.Serialize(new AgentHello(server.Instance.Token, AgentProtocol.Version)));
                var hello = await reader.ReadLineAsync(token);
                Assert.True(AgentJson.Deserialize<AgentHelloResult>(Assert.IsType<string>(hello)).Ok);
                var request = new AgentWireRequest("watch-abort", AgentProtocol.MethodPropertyWatch,
                    AgentJson.ToElement(new AgentPropertyWatchRequest(7, "Text", 10000)), DateTime.UtcNow.AddSeconds(15).Ticks);
                await writer.WriteLineAsync(AgentJson.Serialize(request));
                var line = await reader.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(4), token);
                var response = AgentJson.Deserialize<AgentWireResponse>(Assert.IsType<string>(line));
                Assert.True(response.Status == AgentOutcome.Started, response.Error);
                await target.Started.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
            }

            await target.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task BlockingDispatcherDoesNotMistakeObservationEndForSuccessfulUnsubscription()
    {
        var token = TestContext.Current.CancellationToken;
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new PropertyTarget(resume.Task);
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var request = new AgentPropertyWatchRequest(7, "Text", 100);
            var result = await AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance,
                AgentProtocol.MethodPropertyWatch, request, 5, token);
            Assert.Equal("Elapsed", result.StopReason);
            Assert.Equal("PendingDispatcher", result.Cleanup);
            Assert.False(target.Released);

            var duplicate = await Assert.ThrowsAsync<AgentCallException>(() => AgentClient.InvokeAsync<AgentPropertyWatchResult>(
                server.Instance, AgentProtocol.MethodPropertyWatch, request, 3, token));
            Assert.Equal(AgentOutcome.Rejected, duplicate.Outcome);

            resume.TrySetResult();
            await target.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
        }
        finally
        {
            resume.TrySetResult();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReleasedObservationAllowsAnotherPropertyToUseItsSlot()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            Task<AgentPropertyWatchResult> Watch(int id, int milliseconds, CancellationToken cancellationToken)
                => AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, AgentProtocol.MethodPropertyWatch,
                    new AgentPropertyWatchRequest(id, "Text", milliseconds), 15, cancellationToken);

            var first = Watch(1, 2000, token);
            var remaining = Enumerable.Range(2, 3).Select(id => Watch(id, 10000, cancel.Token)).ToArray();
            for (var count = 0; count < 4; count++)
                await target.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            // 名额占满时真实订阅数恰为 4，不多不少。
            Assert.Equal(4, target.ActiveCount);
            var overflow = await Assert.ThrowsAsync<AgentCallException>(() => Watch(5, 100, token));
            Assert.Equal(AgentOutcome.Rejected, overflow.Outcome);

            var elapsed = await first;
            Assert.Equal("Elapsed", elapsed.StopReason);
            Assert.Equal("Removed", elapsed.Cleanup);
            Assert.Equal("Removed", (await Watch(5, 100, token)).Cleanup);

            await cancel.CancelAsync();
            foreach (var pending in remaining) await Assert.ThrowsAsync<AgentCallException>(() => pending);
        }
        finally
        {
            await cancel.CancelAsync();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedUnsubscriptionHoldsSlotAndRepeatRequestCompletesRetry()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        target.FailNextCleanups(1);
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            var first = await WatchUntilDetachedAsync(server, target, 7, token);
            // 退订第一步成功、第二步抛出：观察结束但订阅仍真实挂着，名额不得释放。
            Assert.Equal("Detached", first.StopReason);
            Assert.Equal("CleanupFailed", first.Cleanup);
            Assert.Equal(1, target.ActiveCount);
            Assert.Equal(1, target.Step1Attempts);
            Assert.Equal(0, target.Step2Attempts);

            // 失败后重复请求：先重试保留的退订，完成后再建立新观察，名额不叠加。
            var second = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", second.Cleanup);
            Assert.Equal(2, target.StartCount);
            Assert.Equal(2, target.ReleaseCount);
            Assert.Equal(3, target.Step1Attempts);
            Assert.Equal(2, target.Step2Attempts);
            Assert.Equal(0, target.ActiveCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PersistentlyFailingUnsubscriptionRejectsRepeatWithoutExtraSubscription()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        target.FailNextCleanups(2);
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            var first = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("CleanupFailed", first.Cleanup);
            Assert.Equal(1, target.ActiveCount);

            // 退订持续失败：同键重复请求必须被拒绝，且不得建立第二个真实订阅。
            var rejected = await Assert.ThrowsAsync<AgentCallException>(() =>
                AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, AgentProtocol.MethodPropertyWatch,
                    new AgentPropertyWatchRequest(7, "Text", 5000), 15, token));
            Assert.Equal(AgentOutcome.Rejected, rejected.Outcome);
            Assert.Equal(1, target.StartCount);
            Assert.Equal(1, target.ActiveCount);

            // 退订恢复后，重复请求先完成保留的退订，再建立新观察。
            var recovered = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", recovered.Cleanup);
            Assert.Equal(2, target.StartCount);
            Assert.Equal(0, target.ActiveCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task StoppedDispatcherIsTreatedAsSafeReleaseForTheSlot()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            Task<AgentPropertyWatchResult> Watch(int id, int milliseconds, CancellationToken cancellationToken)
                => AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, AgentProtocol.MethodPropertyWatch,
                    new AgentPropertyWatchRequest(id, "Text", milliseconds), 15, cancellationToken);

            var observe = Watch(7, 500, token);
            await target.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            // 观察结束后投递退订时 Dispatcher 已关闭：订阅不可能再触发，名额按安全释放处理。
            target.DispatcherStopped = true;
            var stopped = await observe;
            Assert.Equal("Elapsed", stopped.StopReason);
            Assert.Equal("CleanupFailed", stopped.Cleanup);

            target.DispatcherStopped = false;
            var resumed = await Watch(7, 100, token);
            Assert.Equal("Removed", resumed.Cleanup);
            Assert.Equal(2, target.StartCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task FailedEstablishmentFreesSlotForRepeatRequest()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget { FailNextStart = true };
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            var failed = await Assert.ThrowsAsync<AgentCallException>(() =>
                AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, AgentProtocol.MethodPropertyWatch,
                    new AgentPropertyWatchRequest(7, "Text", 5000), 15, token));
            Assert.Equal(AgentOutcome.Rejected, failed.Outcome);
            Assert.Equal(0, target.StartCount);

            var retry = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(1, target.StartCount);
            Assert.Equal(0, target.ActiveCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CancellationBeforeEstablishmentFreesSlotForRepeatRequest()
    {
        var token = TestContext.Current.CancellationToken;
        using var observationToken = CancellationTokenSource.CreateLinkedTokenSource(token);
        var target = new PropertyTarget();
        target.BlockBeforeEstablishment();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var request = new AgentPropertyWatchRequest(7, "Text", 5000);

            var observe = AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance,
                AgentProtocol.MethodPropertyWatch, request, 15, observationToken.Token);
            await target.Queued!.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await observationToken.CancelAsync();
            var cancelled = await Assert.ThrowsAsync<AgentCallException>(() => observe);
            Assert.Equal(AgentOutcome.OutcomeUnknown, cancelled.Outcome);
            Assert.Equal(0, target.StartCount);

            // OutcomeUnknown 由客户端本地抛出；服务端收尾（断线检测→取消→名额归还）是异步的，等它完成再重试。
            await WaitUntilSlotFreeAsync(server, token);
            target.EstablishGate!.TrySetResult();
            var retry = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(1, target.StartCount);
            Assert.Equal(0, target.ActiveCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CancellationWhileEstablishingReleasesSlotOnlyAfterAbandonedStartFinishes()
    {
        var token = TestContext.Current.CancellationToken;
        using var observationToken = CancellationTokenSource.CreateLinkedTokenSource(token);
        var target = new PropertyTarget();
        target.BlockInsideEstablishment();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var request = new AgentPropertyWatchRequest(7, "Text", 10000);

            var observe = AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance,
                AgentProtocol.MethodPropertyWatch, request, 15, observationToken.Token);
            await target.StartEntered!.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await observationToken.CancelAsync();
            var cancelled = await Assert.ThrowsAsync<AgentCallException>(() => observe);
            Assert.Equal(AgentOutcome.OutcomeUnknown, cancelled.Outcome);

            // 建立中的订阅尚未完成收尾：名额保留，同键重复请求必须被拒绝。
            var duplicate = await Assert.ThrowsAsync<AgentCallException>(() =>
                AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, AgentProtocol.MethodPropertyWatch,
                    request, 15, token));
            Assert.Equal(AgentOutcome.Rejected, duplicate.Outcome);
            Assert.Equal(1, target.StartCount);

            target.StartGate!.TrySetResult();
            await target.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(0, target.ActiveCount);
            // 被中止的建立在放行后也释放过一次订阅信号，先取走避免错配下一轮。
            await target.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);

            var retry = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(2, target.StartCount);
            Assert.Equal(2, target.ReleaseCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task DetachedObservationFreesItsSlotForTheSameKey()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            var first = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", first.Cleanup);
            var second = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", second.Cleanup);
            Assert.Equal(2, target.StartCount);
            Assert.Equal(2, target.ReleaseCount);
            Assert.Equal(0, target.ActiveCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task RepeatedWatchCyclesReturnEverySlotAndNeverExceedFourSubscriptions()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            for (var round = 1; round <= 10; round++)
            {
                var result = await WatchUntilDetachedAsync(server, target, 7, token);
                Assert.Equal("Detached", result.StopReason);
                Assert.Equal("Removed", result.Cleanup);
                // 每轮结束：真实订阅归零、名额归还、无累计。
                Assert.Equal(0, target.ActiveCount);
                Assert.Equal(round, target.StartCount);
                Assert.Equal(round, target.ReleaseCount);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task HeldCleanupRetryIsDispatchedOnceWhileDuplicateRequestsAreRejected()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        target.FailNextCleanups(1);
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            Task<AgentPropertyWatchResult> Watch() => AgentClient.InvokeAsync<AgentPropertyWatchResult>(
                server.Instance, AgentProtocol.MethodPropertyWatch,
                new AgentPropertyWatchRequest(7, "Text", 5000), 15, token);

            var first = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("CleanupFailed", first.Cleanup);
            Assert.Equal(1, target.ReleaseDispatchCount);
            await target.ReleaseDispatched.WaitAsync(TimeSpan.FromSeconds(5), token);

            // 形成保留后阻塞 Dispatcher：唯一重试者投递一次，其余同键请求只被拒绝、不再投递。
            target.BlockedDispatcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var retrier = Watch();
            await target.ReleaseDispatched.WaitAsync(TimeSpan.FromSeconds(5), token);

            var rejected1 = await Assert.ThrowsAsync<AgentCallException>(() => Watch());
            var rejected2 = await Assert.ThrowsAsync<AgentCallException>(() => Watch());
            Assert.Equal(AgentOutcome.Rejected, rejected1.Outcome);
            Assert.Equal(AgentOutcome.Rejected, rejected2.Outcome);
            Assert.Equal(2, target.ReleaseDispatchCount);
            Assert.Equal(1, target.StartCount);

            target.BlockedDispatcher.TrySetResult();
            await target.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            await AgentClient.InvokeAsync<AgentGetResult>(server.Instance, "get",
                new AgentGetRequest(7, "value"), 5, token);
            var retry = await retrier;
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(2, target.StartCount);
            Assert.Equal(0, target.ActiveCount);
            // 收尾退订是第三次也是最后一次投递。
            Assert.Equal(3, target.ReleaseDispatchCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ExternallyCanceledReleaseDispatchKeepsSlotWhileDispatcherAlive()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        target.FailNextCleanups(1);
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            Task<AgentPropertyWatchResult> Watch() => AgentClient.InvokeAsync<AgentPropertyWatchResult>(
                server.Instance, AgentProtocol.MethodPropertyWatch,
                new AgentPropertyWatchRequest(7, "Text", 5000), 15, token);

            // 单次退订投递在边界上被取消、Dispatcher 仍存活：拿不到终结证据，
            // 名额与订阅都必须保留，且清理一步都没执行过。
            target.CancelNextReleaseDispatch();
            var first = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("CleanupFailed", first.Cleanup);
            Assert.Equal(1, server.PropertyWatchSlotCount);
            Assert.Equal(1, target.ActiveCount);
            Assert.Equal(0, target.ReleaseCount);
            Assert.Equal(0, target.Step1Attempts);

            // 保留所有权的首次重试同样退订失败：继续拒绝，名额与订阅仍不释放。
            var rejected = await Assert.ThrowsAsync<AgentCallException>(() => Watch());
            Assert.Equal(AgentOutcome.Rejected, rejected.Outcome);
            Assert.Equal(1, server.PropertyWatchSlotCount);
            Assert.Equal(1, target.StartCount);
            Assert.Equal(1, target.ActiveCount);
            Assert.Equal(1, target.Step1Attempts);

            // 退订恢复后，同键请求先完成保留的退订，再建立新观察，名额恢复流转。
            var retry = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(0, server.PropertyWatchSlotCount);
            Assert.Equal(2, target.StartCount);
            Assert.Equal(0, target.ActiveCount);
            Assert.Equal(2, target.ReleaseCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task StoppedGenerationRetriesHeldCleanupBeforeNewGenerationStarts()
    {
        var token = TestContext.Current.CancellationToken;
        var sharedDispatcher = new object();
        var oldDirectory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        var newDirectory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            var oldTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            oldTarget.FailNextCleanups(1);
            var oldServer = await AgentServer.StartAsync(oldTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = oldDirectory.FullName,
            }, token);
            var first = await WatchUntilDetachedAsync(oldServer, oldTarget, 7, token);
            Assert.Equal("CleanupFailed", first.Cleanup);
            Assert.Equal(1, oldServer.PropertyWatchSlotCount);
            Assert.Equal(1, oldTarget.ActiveCount);

            // 停机主动处理保留的待清理所有权：旧代次真实订阅归零，名额归还共享作用域。
            await oldServer.DisposeAsync();
            Assert.Equal(0, oldTarget.ActiveCount);
            Assert.Equal(1, oldTarget.ReleaseCount);
            Assert.Equal(0, oldServer.PropertyWatchSlotCount);
            Assert.Equal(0, oldServer.SharedPropertyWatchSlotCount);

            var newTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            await using var newServer = await AgentServer.StartAsync(newTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = newDirectory.FullName,
            }, token);

            var sameKey = await WatchUntilDetachedAsync(newServer, newTarget, 7, token);
            Assert.Equal("Removed", sameKey.Cleanup);
            Assert.Equal(1, newTarget.StartCount);
            Assert.Equal(0, newTarget.ActiveCount);
            Assert.Equal(0, newServer.SharedPropertyWatchSlotCount);
        }
        finally
        {
            oldDirectory.Delete(recursive: true);
            newDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HeldCleanupRegisteredAfterDisposeScanStillGetsOneStopRetry()
    {
        var token = TestContext.Current.CancellationToken;
        var sharedDispatcher = new object();
        var target = new PropertyTarget { SharedDispatcher = sharedDispatcher };
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            // 观察到期后退订投递被阻塞：名额以「投递在途」形态存在，停机扫描拿不到 held。
            var observe = AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance,
                AgentProtocol.MethodPropertyWatch, new AgentPropertyWatchRequest(7, "Text", 1000), 15, token);
            await target.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            target.BlockedDispatcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = await observe;
            Assert.Equal("PendingDispatcher", pending.Cleanup);
            Assert.Equal(1, server.SharedPropertyWatchSlotCount);

            await server.DisposeAsync();

            // 在途退订在扫描之后才失败 → 晚到 held 由登记时刻补一次单飞停机重试。
            target.FailNextCleanups(1);
            target.BlockedDispatcher!.TrySetResult();
            await target.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await WaitUntilSharedSlotCountAsync(server, 0, token);
            Assert.Equal(0, target.ActiveCount);
            Assert.Equal(1, target.ReleaseCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task RepeatedStopStartCyclesOnSharedDispatcherNeverAccumulateRealSubscriptions()
    {
        var token = TestContext.Current.CancellationToken;
        var sharedDispatcher = new object();
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            for (var cycle = 1; cycle <= 3; cycle++)
            {
                var target = new PropertyTarget { SharedDispatcher = sharedDispatcher };
                target.FailNextCleanups(1);
                var server = await AgentServer.StartAsync(target, new AgentServerOptions
                {
                    PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
                }, token);
                var failed = await WatchUntilDetachedAsync(server, target, 7, token);
                Assert.Equal("CleanupFailed", failed.Cleanup);
                await server.DisposeAsync();
                // 每轮停机后该代次真实订阅与共享名额都归零：循环启停不累积。
                Assert.Equal(0, target.ActiveCount);
                Assert.Equal(0, server.SharedPropertyWatchSlotCount);
            }

            // 末代在干净的共享作用域上可完整占用四组名额。
            var finalTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var finalServer = await AgentServer.StartAsync(finalTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            Task<AgentPropertyWatchResult> Watch(int id, CancellationToken cancellationToken)
                => AgentClient.InvokeAsync<AgentPropertyWatchResult>(finalServer.Instance, AgentProtocol.MethodPropertyWatch,
                    new AgentPropertyWatchRequest(id, "Text", 10000), 15, cancellationToken);

            var occupied = Enumerable.Range(1, 4).Select(id => Watch(id, cancellation.Token)).ToArray();
            for (var count = 0; count < 4; count++)
                await finalTarget.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            var overflow = await Assert.ThrowsAsync<AgentCallException>(() => Watch(5, token));
            Assert.Equal(AgentOutcome.Rejected, overflow.Outcome);
            Assert.Equal(4, finalServer.SharedPropertyWatchSlotCount);

            await cancellation.CancelAsync();
            foreach (var pending in occupied) await Assert.ThrowsAsync<AgentCallException>(() => pending);
            for (var count = 0; count < 4; count++)
                await finalTarget.CleanupDone.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(0, finalTarget.ActiveCount);
            await WaitUntilSharedSlotCountAsync(finalServer, 0, token);
            Assert.Equal(0, finalServer.SharedPropertyWatchSlotCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SharedDispatcherBudgetCapsHeldAndActiveSubscriptionsAcrossGenerations()    {
        var token = TestContext.Current.CancellationToken;
        var sharedDispatcher = new object();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            // 第一代：观察结束退订失败、停机重试也失败 → 持久保留，占共享预算 1。
            var firstTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            firstTarget.FailNextCleanups(100);   // 持久失败：跨代次的有限重试也拿不走它
            var firstServer = await AgentServer.StartAsync(firstTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var failed = await WatchUntilDetachedAsync(firstServer, firstTarget, 7, token);
            Assert.Equal("CleanupFailed", failed.Cleanup);
            await firstServer.DisposeAsync();
            Assert.Equal(1, firstTarget.ActiveCount);
            Assert.Equal(1, firstServer.SharedPropertyWatchSlotCount);

            // 第二代在同一共享 Dispatcher 上最多只能再占 3 个名额：合计真实订阅恒 ≤4。
            var secondTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            await using var secondServer = await AgentServer.StartAsync(secondTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            Task<AgentPropertyWatchResult> Watch(int id, CancellationToken cancellationToken)
                => AgentClient.InvokeAsync<AgentPropertyWatchResult>(secondServer.Instance,
                    AgentProtocol.MethodPropertyWatch, new AgentPropertyWatchRequest(id, "Text", 10000), 15, cancellationToken);

            var occupied = Enumerable.Range(1, 3).Select(id => Watch(id, cancellation.Token)).ToArray();
            for (var count = 0; count < 3; count++)
                await secondTarget.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            var overflow = await Assert.ThrowsAsync<AgentCallException>(() => Watch(4, token));
            Assert.Equal(AgentOutcome.Rejected, overflow.Outcome);
            Assert.Equal(3, secondTarget.ActiveCount);
            Assert.Equal(4, secondServer.SharedPropertyWatchSlotCount);
            Assert.Equal(4, firstTarget.ActiveCount + secondTarget.ActiveCount);

            await cancellation.CancelAsync();
            foreach (var pending in occupied) await Assert.ThrowsAsync<AgentCallException>(() => pending);
            // 客户端在取消时本地抛出；服务端的退订收尾是异步的，等三次清理真正完成再断言。
            for (var count = 0; count < 3; count++)
                await secondTarget.CleanupDone.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(0, secondTarget.ActiveCount);
            await WaitUntilSharedSlotCountAsync(secondServer, 1, token);
            // 第一代持久失败的保留项仍在占用共享预算。
            Assert.Equal(1, secondServer.SharedPropertyWatchSlotCount);
        }
        finally
        {
            await cancellation.CancelAsync();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RecoveredPendingCleanupIsRetriedOncePerNewRequestWithoutUnboundedTasks()
    {
        var token = TestContext.Current.CancellationToken;
        var sharedDispatcher = new object();
        var oldDirectory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        var newDirectory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            var oldTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            oldTarget.FailNextCleanups(2);
            var oldServer = await AgentServer.StartAsync(oldTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = oldDirectory.FullName,
            }, token);
            var failed = await WatchUntilDetachedAsync(oldServer, oldTarget, 7, token);
            Assert.Equal("CleanupFailed", failed.Cleanup);
            await oldServer.DisposeAsync();
            Assert.Equal(1, oldTarget.ActiveCount);
            Assert.Equal(1, oldServer.SharedPropertyWatchSlotCount);
            oldTarget.FailNextCleanups(0);   // 条件恢复

            var newTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            await using var newServer = await AgentServer.StartAsync(newTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = newDirectory.FullName,
            }, token);

            // 新代次的请求各启动一次有限重试：每槽单飞，不随请求数叠加投递。
            var watch = AgentClient.InvokeAsync<AgentPropertyWatchResult>(newServer.Instance,
                AgentProtocol.MethodPropertyWatch, new AgentPropertyWatchRequest(1, "Text", 5000), 15, token);
            await newTarget.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            var duplicate = await Assert.ThrowsAsync<AgentCallException>(() =>
                AgentClient.InvokeAsync<AgentPropertyWatchResult>(newServer.Instance, AgentProtocol.MethodPropertyWatch,
                    new AgentPropertyWatchRequest(1, "Text", 5000), 3, token));
            Assert.Equal(AgentOutcome.Rejected, duplicate.Outcome);

            await oldTarget.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(0, oldTarget.ActiveCount);
            // 首次失败投递、停机重试失败投递、新请求单飞重试各一次——不随请求数叠加。
            Assert.Equal(3, oldTarget.ReleaseDispatchCount);
            await WaitUntilSharedSlotCountAsync(newServer, 1, token);   // 仅剩新代次自己的占位

            await AgentClient.InvokeAsync<AgentGetResult>(newServer.Instance, "get",
                new AgentGetRequest(1, "value"), 5, token);
            var result = await watch;
            Assert.Equal("Removed", result.Cleanup);
            Assert.Equal(0, newServer.SharedPropertyWatchSlotCount);
        }
        finally
        {
            oldDirectory.Delete(recursive: true);
            newDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FrameworkShutdownAtDisposeAbandonesSubscriptionsThatCannotFire()
    {
        var token = TestContext.Current.CancellationToken;
        var sharedDispatcher = new object();
        var oldDirectory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        var newDirectory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            var oldTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            oldTarget.FailNextCleanups(1);
            var oldServer = await AgentServer.StartAsync(oldTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = oldDirectory.FullName,
            }, token);
            var failed = await WatchUntilDetachedAsync(oldServer, oldTarget, 7, token);
            Assert.Equal("CleanupFailed", failed.Cleanup);

            // 框架已终结：订阅不可能再触发，停机放弃它——不执行清理，但必须归还共享名额。
            oldTarget.DispatcherStopped = true;
            await oldServer.DisposeAsync();
            Assert.Equal(0, oldServer.PropertyWatchSlotCount);
            Assert.Equal(0, oldServer.SharedPropertyWatchSlotCount);
            Assert.Equal(0, oldTarget.ReleaseCount);

            var newTarget = new PropertyTarget { SharedDispatcher = sharedDispatcher };
            await using var newServer = await AgentServer.StartAsync(newTarget, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = newDirectory.FullName,
            }, token);
            var watch = await WatchUntilDetachedAsync(newServer, newTarget, 7, token);
            Assert.Equal("Removed", watch.Cleanup);
            Assert.Equal(0, newServer.SharedPropertyWatchSlotCount);
        }
        finally
        {
            oldDirectory.Delete(recursive: true);
            newDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SameGenerationHeldOnOtherKeysAreDrainedByNewKeyRequests()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        target.FailNextCleanups(100);   // 四个键的观察结束退订全部失败 → 四个保留
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            for (var id = 1; id <= 4; id++)
            {
                var failed = await WatchUntilDetachedAsync(server, target, id, token);
                Assert.Equal("CleanupFailed", failed.Cleanup);
            }
            Assert.Equal(4, target.ActiveCount);
            Assert.Equal(4, server.SharedPropertyWatchSlotCount);

            target.FailNextCleanups(0);   // Dispatcher/条件恢复
            // 新键请求因预算占满被拒，但必须顺带启动同代其他键的单飞重试。
            var overflow = await Assert.ThrowsAsync<AgentCallException>(() =>
                AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance, AgentProtocol.MethodPropertyWatch,
                    new AgentPropertyWatchRequest(5, "Text", 5000), 15, token));
            Assert.Equal(AgentOutcome.Rejected, overflow.Outcome);

            for (var count = 0; count < 4; count++)
                await target.CleanupDone.WaitAsync(TimeSpan.FromSeconds(5), token);
            await WaitUntilSharedSlotCountAsync(server, 0, token);
            Assert.Equal(0, target.ActiveCount);
            // 投递构成：4 次观察结束（失败）+ 后续每次观察请求对仍持槽 held 的单飞尝试（1+2+3=6，均失败）
            // + 恢复后溢出请求的 4 次单飞重试（成功）——每请求至多为每个 held 启动一次，无循环无叠加。
            Assert.Equal(14, target.ReleaseDispatchCount);

            var retry = await WatchUntilDetachedAsync(server, target, 5, token);
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CancelledSameKeyRetryWaitLeavesNoZombieSlotAfterRecovery()
    {
        var token = TestContext.Current.CancellationToken;
        using var observationToken = CancellationTokenSource.CreateLinkedTokenSource(token);
        var target = new PropertyTarget();
        target.FailNextCleanups(1);
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var request = new AgentPropertyWatchRequest(7, "Text", 5000);

            var first = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("CleanupFailed", first.Cleanup);
            target.FailNextCleanups(0);

            // 同键重试的等待受请求取消约束：取消后连接 worker 不再挂在 Dispatcher 上，
            // 但清理任务仍持有单飞与释放责任；恢复后名额必须被移除而不是留下占位僵尸。
            target.BlockedDispatcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await target.ReleaseDispatched.WaitAsync(TimeSpan.FromSeconds(5), token);   // 取走首轮投递信号
            await using var relay = new DisconnectHoldingRelay(server.Instance, token);
            var retry = AgentClient.InvokeAsync<AgentPropertyWatchResult>(relay.Instance,
                AgentProtocol.MethodPropertyWatch, request, 15, observationToken.Token);
            await target.ReleaseDispatched.WaitAsync(TimeSpan.FromSeconds(5), token);   // 同键重试投递已开始
            await observationToken.CancelAsync();
            var cancelled = await Assert.ThrowsAsync<AgentCallException>(() => retry);
            Assert.Equal(AgentOutcome.OutcomeUnknown, cancelled.Outcome);
            await relay.ClientDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            target.BlockedDispatcher!.TrySetResult();
            await target.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            // 中继继续保持 Agent 端连接。客户端返回时，显式取消应已由服务端确认。
            if (!relay.ForwardedCancel)
            {
                await target.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
                await AgentClient.InvokeAsync<AgentGetResult>(server.Instance, "get",
                    new AgentGetRequest(7, "value"), 5, token);
            }
            await WaitUntilSharedSlotCountAsync(server, 0, token);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"取消转发={relay.ForwardedCancel}；旧退订恢复后 start={target.StartCount}, release={target.ReleaseCount}, active={target.ActiveCount}, peak={target.PeakActiveCount}");
            Assert.True(relay.ForwardedCancel, "观察取消应到达 Agent reader，且有真实回执。撤消 IPC 断开这一竞争变量后，应不会启动同键观察。");
            Assert.Equal(1, target.StartCount);
            Assert.Equal(1, target.ReleaseCount);
            Assert.Equal(0, target.ActiveCount);
            Assert.Equal(1, target.PeakActiveCount);

            var third = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", third.Cleanup);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
            Assert.Equal(2, target.StartCount);
            Assert.Equal(2, target.ReleaseCount);
            Assert.Equal(0, target.ActiveCount);
            Assert.Equal(1, target.PeakActiveCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ShortDeadlineBoundsSameKeyRetryWaitOverRealPipe()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new PropertyTarget();
        target.FailNextCleanups(1);
        var directory = Directory.CreateTempSubdirectory("sharpsight-observe-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            var first = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("CleanupFailed", first.Cleanup);
            target.FailNextCleanups(0);

            target.BlockedDispatcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await target.ReleaseDispatched.WaitAsync(TimeSpan.FromSeconds(5), token);   // 取走首轮投递信号

            // 固定短截止的真实管道（保持连接不断开）：服务端必须在截止内回报明确可重试，
            // 而不是把同键等待挂到 Dispatcher 恢复为止。
            await using (var pipe = new NamedPipeClientStream(
                ".", server.Instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(3000, token);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync(AgentJson.Serialize(new AgentHello(server.Instance.Token, AgentProtocol.Version)));
                var hello = await reader.ReadLineAsync(token);
                Assert.True(AgentJson.Deserialize<AgentHelloResult>(Assert.IsType<string>(hello)).Ok);

                var request = new AgentWireRequest("short-deadline", AgentProtocol.MethodPropertyWatch,
                    AgentJson.ToElement(new AgentPropertyWatchRequest(7, "Text", 5000)),
                    DateTime.UtcNow.AddMilliseconds(700).Ticks);
                await writer.WriteLineAsync(AgentJson.Serialize(request));

                var startedLine = await reader.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Equal(AgentOutcome.Started, AgentJson.Deserialize<AgentWireResponse>(Assert.IsType<string>(startedLine)).Status);
                var responseLine = await reader.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                var response = AgentJson.Deserialize<AgentWireResponse>(Assert.IsType<string>(responseLine));
                // Dispatcher 仍在阻塞：窗口超时 → 明确可重试的拒绝，而非挂住不回。
                Assert.Equal(AgentOutcome.Rejected, response.Status);
                Assert.Contains("请稍后重试", response.Error);
            }

            // 超时放弃的只是等待：后台单飞退订仍在途，恢复后完成并归还名额。
            Assert.Equal(2, target.ReleaseDispatchCount);
            target.BlockedDispatcher!.TrySetResult();
            await target.ReleasedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await WaitUntilSharedSlotCountAsync(server, 0, token);

            var retry = await WatchUntilDetachedAsync(server, target, 7, token);
            Assert.Equal("Removed", retry.Cleanup);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>发起一次观察，等待真实订阅建立后用 get 驱动 Detached 结束并取回结果。</summary>
    private static async Task<AgentPropertyWatchResult> WatchUntilDetachedAsync(
        AgentServer server, PropertyTarget target, int nodeId, CancellationToken token)
    {
        var observe = AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance,
            AgentProtocol.MethodPropertyWatch, new AgentPropertyWatchRequest(nodeId, "Text", 5000), 15, token);
        await target.Subscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
        await AgentClient.InvokeAsync<AgentGetResult>(server.Instance, "get",
            new AgentGetRequest(nodeId, "value"), 5, token);
        return await observe;
    }

    /// <summary>等待服务端把观察名额归还（取消/断线后的收尾在服务端异步完成）。</summary>
    private static async Task WaitUntilSlotFreeAsync(AgentServer server, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (server.PropertyWatchSlotCount != 0)
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("服务端未在 5 秒内归还观察名额。");
            await Task.Delay(10, token);
        }
    }

    /// <summary>等待共享作用域的名额数达到期望值（退订确认到名额移除之间存在异步间隙）。</summary>
    private static async Task WaitUntilSharedSlotCountAsync(AgentServer server, int expected, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (server.SharedPropertyWatchSlotCount != expected)
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(
                    $"共享名额数未在 5 秒内达到 {expected}（当前 {server.SharedPropertyWatchSlotCount}）。");
            await Task.Delay(10, token);
        }
    }

    private sealed class DisconnectHoldingRelay : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly Task _run;
        private int _forwardedCancel;
        public AgentInstance Instance { get; }
        public bool ForwardedCancel => Volatile.Read(ref _forwardedCancel) != 0;
        public TaskCompletionSource ClientDisconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DisconnectHoldingRelay(AgentInstance target, CancellationToken token)
        {
            Instance = target with { PipeName = $"sharpsight-test-relay-{Guid.NewGuid():N}" };
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            _run = RunAsync(target.PipeName, _stop.Token);
        }

        private async Task RunAsync(string targetPipe, CancellationToken token)
        {
            await using var front = new NamedPipeServerStream(Instance.PipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await using var back = new NamedPipeClientStream(".", targetPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await front.WaitForConnectionAsync(token);
            await back.ConnectAsync(token);
            await Task.WhenAll(ForwardRequestsAsync(front, back, token), ForwardResponsesAsync(back, front, token));
        }

        private async Task ForwardRequestsAsync(Stream front, Stream back, CancellationToken token)
        {
            using var reader = new StreamReader(front, leaveOpen: true);
            await using var writer = new StreamWriter(back, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            while (await reader.ReadLineAsync(token) is { } line)
            {
                if (line.Contains("\"method\":\"cancel\"", StringComparison.Ordinal))
                    Volatile.Write(ref _forwardedCancel, 1);
                await writer.WriteLineAsync(line.AsMemory(), token);
            }
            ClientDisconnected.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }

        private static async Task ForwardResponsesAsync(Stream back, Stream front, CancellationToken token)
        {
            try { await back.CopyToAsync(front, token); }
            catch (IOException) when (!front.CanWrite || front is PipeStream { IsConnected: false }) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _run; }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally { _stop.Dispose(); }
        }
    }

    private sealed class PropertyTarget(Task? dispatcherResume = null) : IAgentTarget
    {
        private AgentPropertyObservation? _active;
        private int _cleanupFailures;
        private int _cancelNextRelease;

        // 观察生命周期探测开关：默认 null/false 时行为与既有用例一致。
        public TaskCompletionSource? Queued { get; private set; }
        public TaskCompletionSource? EstablishGate { get; private set; }
        public TaskCompletionSource? StartEntered { get; private set; }
        public TaskCompletionSource? StartGate { get; private set; }
        public bool DispatcherStopped { get; set; }
        public bool FailNextStart { get; set; }
        /// <summary>非 null 时后续派发在此阻塞（模拟无响应的 Dispatcher）。</summary>
        public TaskCompletionSource? BlockedDispatcher { get; set; }
        /// <summary>模拟框架 Dispatcher 已进入终结；默认 false = 仍存活。</summary>
        public bool UiDispatcherShuttingDown => DispatcherStopped;
        /// <summary>共享 Dispatcher 作用域：多个代次目标指向同一对象即共享观察限额与待清理所有权。</summary>
        public object? SharedDispatcher { get; set; }
        public object ObservationScope => SharedDispatcher ?? this;
        public int ActiveCount;
        public int PeakActiveCount;
        public int QueuedReads;
        public int StartCount;
        public int ReleaseCount;
        public int Step1Attempts;
        public int Step2Attempts;
        /// <summary>退订投递（RunOnUiAsync&lt;bool&gt;）的实际次数。</summary>
        public int ReleaseDispatchCount;
        public SemaphoreSlim ReleaseDispatched { get; } = new(0);
        /// <summary>每次清理成功完成后释放一个信号，供测试确定性等待退订真正落地。</summary>
        public SemaphoreSlim CleanupDone { get; } = new(0);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim Subscribed { get; } = new(0);
        public TaskCompletionSource ReleasedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Released { get; private set; }
        public AgentCapabilities Capabilities { get; } = new("Test", "1", "1", ["property-watch"]);
        public string? MainWindowTitle => null;

        /// <summary>排队建立（操作不执行），用于建立前取消场景。</summary>
        public void BlockBeforeEstablishment()
        {
            Queued = new(TaskCreationOptions.RunContinuationsAsynchronously);
            EstablishGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>操作开始执行后仍允许因取消提前返回，用于建立中取消场景。</summary>
        public void BlockInsideEstablishment()
        {
            StartEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            StartGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>让接下来 n 次退订在第一步成功后、第二步抛出（部分失败）。</summary>
        public void FailNextCleanups(int times) => Volatile.Write(ref _cleanupFailures, times);

        /// <summary>下一次退订投递在边界上被取消（Dispatcher 仍存活）。</summary>
        public void CancelNextReleaseDispatch() => Volatile.Write(ref _cancelNextRelease, 1);

        public AgentPropertyObservation StartPropertyWatch(AgentPropertyWatchRequest request)
        {
            if (FailNextStart)
            {
                FailNextStart = false;
                throw new AgentOperationException(AgentOutcome.Rejected, "simulated establishment failure");
            }
            Interlocked.Increment(ref StartCount);
            var activeCount = Interlocked.Increment(ref ActiveCount);
            var peak = Volatile.Read(ref PeakActiveCount);
            while (activeCount > peak)
            {
                var previous = Interlocked.CompareExchange(ref PeakActiveCount, activeCount, peak);
                if (previous == peak) break;
                peak = previous;
            }
            StartEntered?.TrySetResult();
            StartGate?.Task.GetAwaiter().GetResult();
            var active = new AgentPropertyObservation(request.NodeId, request.Property, new("Scalar", "String", "Alice"));
            active.SetCleanup(() =>
            {
                // 第一步：幂等的解绑尝试（无论重试多少次都允许再次执行）。
                Interlocked.Increment(ref Step1Attempts);
                if (Volatile.Read(ref _cleanupFailures) > 0)
                {
                    Interlocked.Decrement(ref _cleanupFailures);
                    throw new InvalidOperationException("simulated unsubscribe failure");
                }
                // 第二步：第一步成功后才执行的真正解除订阅。
                Interlocked.Increment(ref Step2Attempts);
                _active = null;
                Interlocked.Decrement(ref ActiveCount);
                Interlocked.Increment(ref ReleaseCount);
                Released = true;
                ReleasedSignal.TrySetResult();
                CleanupDone.Release();
            });
            _active = active;
            Started.TrySetResult();
            Subscribed.Release();
            return active;
        }

        public AgentGetResult Get(AgentGetRequest request)
        {
            if (request.What == "queued-probe") Interlocked.Increment(ref QueuedReads);
            if (request.What is "independent-probe" or "queued-probe") return new AgentGetResult(request.What, null);
            _active?.Record(new("Scalar", "String", "Alice"), new("Scalar", "String", "Bob"));
            _active?.End("Detached");
            return new AgentGetResult("Bob", null);
        }

        public async Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            // 只有退订以 bool 返回投递；在入口计数可断言重复请求没有追加投递。
            if (typeof(T) == typeof(bool))
            {
                Interlocked.Increment(ref ReleaseDispatchCount);
                ReleaseDispatched.Release();
                if (Interlocked.Exchange(ref _cancelNextRelease, 0) == 1)
                    throw new TaskCanceledException();
            }
            cancellationToken.ThrowIfCancellationRequested();
            // 模拟框架 Dispatcher 已关闭：投递的操作像 WPF/Avalonia 一样被立即中止。
            if (DispatcherStopped) throw new TaskCanceledException();
            if (EstablishGate is not null && !Started.Task.IsCompleted)
            {
                Queued!.TrySetResult();
                await EstablishGate.Task.WaitAsync(cancellationToken);
            }
            else if (StartGate is not null && !Started.Task.IsCompleted)
            {
                var running = Task.Run(operation);
                await Task.WhenAny(StartEntered!.Task, running);
                await Task.WhenAny(running, Task.Delay(Timeout.Infinite, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                return await running;
            }
            else if (dispatcherResume is not null && Started.Task.IsCompleted)
            {
                await dispatcherResume.WaitAsync(cancellationToken);
            }
            else if (BlockedDispatcher is not null)
            {
                await BlockedDispatcher.Task.WaitAsync(cancellationToken);
            }
            return operation();
        }

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }
}
