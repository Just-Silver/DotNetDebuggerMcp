using System.ComponentModel;
using System.Collections.Specialized;
using System.Windows.Input;
using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// object-watch（Phase 02 对象观察）真实管道用例：与 property-watch 共享 Phase 01 的
/// 观察名额、退订失败所有权与截止生命周期；槽键带 node/object 域区分。
/// </summary>
public sealed class RuntimeObjectWatchIpcTests
{
    [Fact]
    public async Task WatchRejectsRequestWithoutAReferenceOrNodeBeforeClaimingASlot()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var error = await Assert.ThrowsAsync<AgentCallException>(() =>
                WatchAsync(server, new AgentObjectWatchRequest(DurationMilliseconds: 100), token));
            Assert.Equal(AgentOutcome.Rejected, error.Outcome);
            Assert.Contains("请提供一个控件节点或一个对象引用", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);

            var observe = WatchAsync(server, new AgentObjectWatchRequest(NodeId: 7,
                Kind: "datacontext", DurationMilliseconds: 100), token);
            await target.DataContextSubscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            target.EndDataContext("Done");
            var result = await observe;
            Assert.Equal("Done", result.StopReason);
            Assert.Equal("Removed", result.Cleanup);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
        }
        finally { directory.Delete(recursive: true); }
    }
    [Fact]
    public async Task DataContextWatchReportsFrameworkEvidenceAndSharedLifecycle()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            var observe = WatchAsync(server, new AgentObjectWatchRequest(NodeId: 7, Kind: "datacontext"), token);
            await target.DataContextSubscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(7, target.LastDataContextNode);
            var recordedOn = Environment.CurrentManagedThreadId;
            target.RecordDataContext("Old", "New");
            target.EndDataContext("Detached");

            var result = await observe;
            Assert.Equal("datacontext", result.Kind);
            Assert.Equal(7, result.NodeId);
            Assert.Null(result.Reference);
            Assert.Equal("", result.Property);
            Assert.Equal("Init", result.Initial.Value);
            Assert.Equal("New", result.Current.Value);
            Assert.Equal(1, result.Total);
            var change = Assert.Single(result.Changes);
            Assert.Equal("Old", change.OldValue?.Value);
            Assert.Equal("New", change.NewValue?.Value);
            Assert.Equal("DataContext", change.Property);
            Assert.Equal(recordedOn, change.ThreadId);
            Assert.Equal("Detached", result.StopReason);
            Assert.Equal("Removed", result.Cleanup);
            Assert.Equal(1, target.DataContextReleaseCount);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PropertyWatchOnObjectRecordsEventFieldsWithoutEvaluatingBusinessCode()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);

            var observe = WatchAsync(server, new AgentObjectWatchRequest(Reference: reference), token);
            await WaitUntilAsync(() => vm.AddAttempts >= 1, token);

            var raisedOn = 0;
            var notifier = new Thread(() =>
            {
                raisedOn = Environment.CurrentManagedThreadId;
                vm.Raise("Name");
            }) { Name = "vm-notify" };
            notifier.Start();
            notifier.Join();
            vm.Raise(null);

            var result = await observe;
            Assert.Equal("property", result.Kind);
            Assert.Equal(reference, result.Reference);
            Assert.Null(result.NodeId);
            Assert.Equal("", result.Property);
            Assert.Equal(2, result.Total);
            var first = result.Changes[0];
            Assert.Equal("Name", first.Property);
            Assert.Null(first.OldValue);
            Assert.Null(first.NewValue);
            Assert.Equal(raisedOn, first.ThreadId);
            Assert.Equal("vm-notify", first.ThreadName);
            Assert.Equal("", result.Changes[1].Property);
            Assert.Equal("Elapsed", result.StopReason);
            Assert.Equal("Removed", result.Cleanup);
            // 默认不触发 Getter：观察期间业务属性读取次数必须为 0。
            Assert.Equal(0, vm.GetterCalls);
            Assert.Equal(0, vm.ActiveHandlers);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PropertyWatchKeepsOnlyRequestedPropertyAndAllChangedEvents()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);

            var observe = WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, Property: "Name"), token);
            await WaitUntilAsync(() => vm.AddAttempts >= 1, token);
            vm.Raise("Other");
            vm.Raise("Name");
            vm.Raise(null);

            var result = await observe;
            Assert.Equal("Name", result.Property);
            Assert.Equal(2, result.Total);
            Assert.Equal("Name", result.Changes[0].Property);
            // 事件属性名为空表示「全部变化」，过滤请求下同样必须保留。
            Assert.Equal("", result.Changes[1].Property);
            Assert.Equal(0, vm.GetterCalls);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CollectionWatchReportsActionCountIndexWithoutTouchingItems()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var list = new WatchableList();
            target.AddContext(2, list);
            var reference = await GetContextReferenceAsync(server, 2, token);

            var observe = WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, Kind: "collection"), token);
            await WaitUntilAsync(() => list.AddAttempts >= 1, token);
            list.RaiseAdd(new PoisonItem(), new PoisonItem());
            list.RaiseRemove(1, 0);
            list.RaiseReset();

            var result = await observe;
            Assert.Equal("collection", result.Kind);
            Assert.Equal(3, result.Total);
            var add = result.Changes[0];
            Assert.Equal("Add", add.CollectionAction);
            Assert.Equal(2, add.CollectionCount);
            Assert.Equal(0, add.CollectionIndex);
            Assert.Null(add.OldValue);
            Assert.Null(add.NewValue);
            var remove = result.Changes[1];
            Assert.Equal("Remove", remove.CollectionAction);
            Assert.Equal(1, remove.CollectionCount);
            Assert.Equal(0, remove.CollectionIndex);
            var reset = result.Changes[2];
            Assert.Equal("Reset", reset.CollectionAction);
            Assert.Null(reset.CollectionCount);
            Assert.Null(reset.CollectionIndex);
            Assert.Equal("Elapsed", result.StopReason);
            Assert.Equal("Removed", result.Cleanup);
            Assert.Equal(0, list.ActiveHandlers);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task WatchRejectsKindAndTargetMismatches()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);

            await ExpectRejectedAsync(server, new AgentObjectWatchRequest(Reference: reference, Kind: "datacontext"), token);
            await ExpectRejectedAsync(server, new AgentObjectWatchRequest(NodeId: 3, Kind: "property"), token);
            await ExpectRejectedAsync(server, new AgentObjectWatchRequest(NodeId: 3, Kind: "collection"), token);
            await ExpectRejectedAsync(server, new AgentObjectWatchRequest(Reference: reference, Kind: "bogus"), token);
            await ExpectRejectedAsync(server, new AgentObjectWatchRequest(), token);
            await ExpectRejectedAsync(server, new AgentObjectWatchRequest(Reference: reference, NodeId: 3), token);

            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
            Assert.Equal(0, vm.AddAttempts);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task WatchRejectsDurationAndFilterViolations()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);

            await ExpectRejectedAsync(server,
                new AgentObjectWatchRequest(Reference: reference, DurationMilliseconds: 50), token);
            await ExpectRejectedAsync(server,
                new AgentObjectWatchRequest(Reference: reference, DurationMilliseconds: 20000), token);
            await ExpectRejectedAsync(server,
                new AgentObjectWatchRequest(Reference: reference, Property: new string('x', 257)), token);
            await ExpectRejectedAsync(server,
                new AgentObjectWatchRequest(Reference: reference, Kind: "collection", Property: "Name"), token);
            await ExpectRejectedAsync(server,
                new AgentObjectWatchRequest(NodeId: 3, Kind: "datacontext", Property: "X"), token);

            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
            Assert.Equal(0, vm.AddAttempts);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task WatchRejectsObjectsWithoutRequestedChangeInterface()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var list = new WatchableList();
            target.AddContext(2, list);
            var vmReference = await GetContextReferenceAsync(server, 1, token);
            var listReference = await GetContextReferenceAsync(server, 2, token);

            var notInpc = await ExpectRejectedAsync(server,
                new AgentObjectWatchRequest(Reference: listReference, Kind: "property"), token);
            GC.KeepAlive(list);
            Assert.Contains("INotifyPropertyChanged", notInpc);
            var notIncc = await ExpectRejectedAsync(server,
                new AgentObjectWatchRequest(Reference: vmReference, Kind: "collection"), token);
            Assert.Contains("INotifyCollectionChanged", notIncc);

            // 失败的建立不占名额：正确类型随后仍能建立并完整走完生命周期。
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
            var observe = WatchAsync(server, new AgentObjectWatchRequest(Reference: vmReference), token);
            await WaitUntilAsync(() => vm.AddAttempts >= 1, token);
            var result = await observe;
            Assert.Equal("Elapsed", result.StopReason);
            Assert.Equal("Removed", result.Cleanup);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ObjectWatchSharesPhase01ObservationBudgetAcrossDomains()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm1 = target.AddViewModel(1);
            var vm2 = target.AddViewModel(2);
            var vm3 = target.AddViewModel(3);
            target.AddContext(4, new WatchableViewModel());
            var reference1 = await GetContextReferenceAsync(server, 1, token);
            var reference2 = await GetContextReferenceAsync(server, 2, token);
            var reference3 = await GetContextReferenceAsync(server, 3, token);

            // Phase 01 属性观察与 Phase 02 对象观察共享同一份四名额预算。
            var propertyWatch = AgentClient.InvokeAsync<AgentPropertyWatchResult>(server.Instance,
                AgentProtocol.MethodPropertyWatch, new AgentPropertyWatchRequest(9, "Text", 2000), 15, cancellation.Token);
            var objectWatch1 = WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference1, DurationMilliseconds: 2000), cancellation.Token);
            var objectWatch2 = WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference2, DurationMilliseconds: 2000), cancellation.Token);
            var dataContextWatch = WatchAsync(server,
                new AgentObjectWatchRequest(NodeId: 4, Kind: "datacontext", DurationMilliseconds: 2000), cancellation.Token);

            await target.PropertySubscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            await WaitUntilAsync(() => vm1.AddAttempts >= 1 && vm2.AddAttempts >= 1, token);
            await target.DataContextSubscribed.WaitAsync(TimeSpan.FromSeconds(5), token);
            await WaitUntilAsync(() => server.SharedPropertyWatchSlotCount == 4, token);

            var overflow = await Assert.ThrowsAsync<AgentCallException>(() => WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference3, DurationMilliseconds: 100), token));
            Assert.Equal(AgentOutcome.Rejected, overflow.Outcome);
            Assert.Equal(4, server.SharedPropertyWatchSlotCount);
            Assert.Equal(0, vm3.AddAttempts);

            var propertyResult = await propertyWatch;
            Assert.Equal("Elapsed", propertyResult.StopReason);
            Assert.Equal(1, target.PropertyReleaseCount);
            var result1 = await objectWatch1;
            Assert.Equal("Elapsed", result1.StopReason);
            Assert.Equal("Removed", result1.Cleanup);
            var result2 = await objectWatch2;
            Assert.Equal("Elapsed", result2.StopReason);
            var dataContextResult = await dataContextWatch;
            Assert.Equal("Elapsed", dataContextResult.StopReason);
            Assert.Equal("Removed", dataContextResult.Cleanup);
            await WaitUntilAsync(() => server.SharedPropertyWatchSlotCount == 0, token);
        }
        finally
        {
            await cancellation.CancelAsync();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DuplicateObjectWatchOnSameReferenceAndKindIsRejected()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);

            var first = WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, Property: "Name", DurationMilliseconds: 1500), token);
            await WaitUntilAsync(() => vm.AddAttempts >= 1, token);

            // 同引用同 kind 的第二个观察（即使过滤不同）必须被拒绝，且不得叠加真实订阅。
            var duplicate = await Assert.ThrowsAsync<AgentCallException>(() => WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, Property: "Count", DurationMilliseconds: 1500), token));
            Assert.Equal(AgentOutcome.Rejected, duplicate.Outcome);
            Assert.Equal(1, vm.AddAttempts);

            var result = await first;
            Assert.Equal("Elapsed", result.StopReason);
            Assert.Equal("Removed", result.Cleanup);
            Assert.Equal(0, vm.ActiveHandlers);
            Assert.Equal(0, server.SharedPropertyWatchSlotCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task FailedUnsubscriptionHoldsObjectSlotUntilRetryCompletes()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);
            vm.FailNextRemove();

            var first = await WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, DurationMilliseconds: 200), token);
            Assert.Equal("Elapsed", first.StopReason);
            Assert.Equal("CleanupFailed", first.Cleanup);
            Assert.Equal(1, vm.ActiveHandlers);
            Assert.Equal(1, server.SharedPropertyWatchSlotCount);

            // 退订失败保留所有权：同键请求先完成保留的退订，再建立新观察，名额不叠加。
            var second = await WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, DurationMilliseconds: 200), token);
            Assert.Equal("Removed", second.Cleanup);
            Assert.Equal(2, vm.AddAttempts);
            Assert.Equal(0, vm.ActiveHandlers);
            await WaitUntilAsync(() => server.SharedPropertyWatchSlotCount == 0, token);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task AddFailureBeforeAttachRollsBackOwnershipAndFreesSlot()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);
            vm.FailNextAdd();

            var error = await Assert.ThrowsAsync<AgentCallException>(() =>
                WatchAsync(server, new AgentObjectWatchRequest(Reference: reference), token));
            Assert.Equal(AgentOutcome.Failed, error.Outcome);
            Assert.Contains("建立观察订阅失败", error.Message);
            Assert.Equal(1, vm.AddAttempts);
            // add 抛错后所有权不确定：必须尽力撤销一次。
            Assert.Equal(1, vm.RemoveAttempts);
            Assert.Equal(0, vm.ActiveHandlers);
            await WaitUntilAsync(() => server.SharedPropertyWatchSlotCount == 0, token);

            var retry = await WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, DurationMilliseconds: 200), token);
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(2, vm.AddAttempts);
            Assert.Equal(0, vm.ActiveHandlers);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task AddFailureAfterAttachRollsBackTheActualSubscription()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);
            vm.AttachThenThrowOnce();

            // 自定义事件访问器「先挂后抛」：建立必须失败，且实际已挂上的订阅要被撤销干净。
            var error = await Assert.ThrowsAsync<AgentCallException>(() =>
                WatchAsync(server, new AgentObjectWatchRequest(Reference: reference), token));
            Assert.Equal(AgentOutcome.Failed, error.Outcome);
            Assert.Contains("建立观察订阅失败", error.Message);
            Assert.Equal(1, vm.AddAttempts);
            Assert.Equal(1, vm.RemoveAttempts);
            Assert.Equal(0, vm.ActiveHandlers);
            await WaitUntilAsync(() => server.SharedPropertyWatchSlotCount == 0, token);

            var retry = await WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, DurationMilliseconds: 200), token);
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(2, vm.AddAttempts);
            Assert.Equal(0, vm.ActiveHandlers);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>
    /// attach 抛错且回滚 remove 也抛错 = 真实订阅所有权未知：名额不得提前归还，
    /// 同键后续请求必须先经 held 单飞重试完成真实退订，才允许建立新观察（有界、不叠加）。
    /// </summary>
    [Fact]
    public async Task UnknownOwnershipFailureHoldsSlotUntilHeldRetryConfirmsRealUnsubscribe()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);
            var vm = target.AddViewModel(1);
            var reference = await GetContextReferenceAsync(server, 1, token);
            vm.AttachThenThrowOnce();   // add：先挂后抛 → handler 实际已挂上
            vm.FailNextRemove();        // 回滚 remove 抛错 → 所有权未知
            vm.FailNextRemove();        // 首次收尾退订也抛错 → 清理所有权保留

            var error = await Assert.ThrowsAsync<AgentCallException>(() =>
                WatchAsync(server, new AgentObjectWatchRequest(Reference: reference), token));
            Assert.Equal(AgentOutcome.Failed, error.Outcome);
            Assert.Contains("订阅状态未确认", error.Message);
            Assert.Equal(1, vm.AddAttempts);
            Assert.Equal(1, vm.ActiveHandlers);      // 活对象上确有未撤下的 handler
            // 退订未确认前名额不得归还：未知所有权必须占住共享额度（否则重复请求在活对象上累积 handler）。
            Assert.Equal(1, server.SharedPropertyWatchSlotCount);
            // 回滚 + 收尾各尝试过一次真实 remove，而不是建立失败后什么都不做。
            Assert.Equal(2, vm.RemoveAttempts);

            // 同键请求：held 单飞重试先完成真实退订，再建立新观察，名额不叠加。
            var retry = await WatchAsync(server,
                new AgentObjectWatchRequest(Reference: reference, DurationMilliseconds: 200), token);
            Assert.Equal("Removed", retry.Cleanup);
            Assert.Equal(2, vm.AddAttempts);
            Assert.Equal(4, vm.RemoveAttempts);      // held 重试 + 新观察收尾各一次
            Assert.Equal(0, vm.ActiveHandlers);      // 旧 handler 已真实撤下，新观察收尾后归零
            await WaitUntilAsync(() => server.SharedPropertyWatchSlotCount == 0, token);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task WatchDoesNotKeepBusinessObjectAlive()
    {
        var token = TestContext.Current.CancellationToken;
        var target = new RuntimeWatchTarget();
        var directory = Directory.CreateTempSubdirectory("sharpsight-object-watch-");
        try
        {
            await using var server = await AgentServer.StartAsync(target, new AgentServerOptions
            {
                PipeName = $"sharpsight-test-{Guid.NewGuid():N}", DiscoveryDirectory = directory.FullName,
            }, token);

            // 建立后测试侧不再持有业务对象：观察闭包只持弱引用，不得把它钉住。
            var (observe, weak) = await StartWatchLeavingNoStrongRootAsync(target, server, token);
            Collect();
            Assert.False(weak.IsAlive, "观察订阅不得钉住业务对象。");

            var result = await observe;
            Assert.Equal("Elapsed", result.StopReason);
            // 源已回收：退订无从执行，按确认完成归还名额。
            Assert.Equal("Removed", result.Cleanup);
            await WaitUntilAsync(() => server.SharedPropertyWatchSlotCount == 0, token);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>建立一次对象观察并只把观察任务与弱引用交还调用方，强引用随本方法结束消亡。</summary>
    private static async Task<(Task<AgentObjectWatchResult> Observe, WeakReference Weak)> StartWatchLeavingNoStrongRootAsync(
        RuntimeWatchTarget target, AgentServer server, CancellationToken token)
    {
        var vm = new WatchableViewModel();
        var weak = new WeakReference(vm);
        target.AddContext(1, vm);
        var reference = await GetContextReferenceAsync(server, 1, token);
        var observe = WatchAsync(server,
            new AgentObjectWatchRequest(Reference: reference, DurationMilliseconds: 2000), token);
        await WaitUntilAsync(() => vm.AddAttempts >= 1, token);
        // 清空捕获：闭包字段随本方法返回不再指向业务对象，GC 断言才只考验订阅闭包的弱引用。
        vm = null!;
        return (observe, weak);
    }

    private static void Collect()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
    }

    private static Task<AgentObjectWatchResult> WatchAsync(AgentServer server, AgentObjectWatchRequest request,
        CancellationToken token)
        => AgentClient.InvokeAsync<AgentObjectWatchResult>(server.Instance, AgentProtocol.MethodObjectWatch,
            request, 15, token);

    private static async Task<string> GetContextReferenceAsync(AgentServer server, int nodeId, CancellationToken token)
    {
        var result = await AgentClient.InvokeAsync<AgentDataContextResult>(server.Instance,
            AgentProtocol.MethodDataContext, new AgentDataContextRequest(nodeId), 5, token);
        return result.Context.Reference
            ?? throw new InvalidOperationException("data-context 未返回对象引用。");
    }

    private static async Task<string> ExpectRejectedAsync(AgentServer server, AgentObjectWatchRequest request,
        CancellationToken token)
    {
        var error = await Assert.ThrowsAsync<AgentCallException>(() =>
            AgentClient.InvokeAsync<AgentObjectWatchResult>(server.Instance, AgentProtocol.MethodObjectWatch,
                request, 5, token));
        Assert.Equal(AgentOutcome.Rejected, error.Outcome);
        return error.Message;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("条件未在 5 秒内满足。");
            await Task.Delay(10, token);
        }
    }

    private sealed class RuntimeWatchTarget : IAgentTarget, IAgentRuntimeInspectionTarget
    {
        private readonly Dictionary<int, WeakReference> _contexts = [];
        private int _propertyReleaseCount;
        private int _dataContextReleaseCount;

        public AgentCapabilities Capabilities { get; } = new("Test", "1", "1",
            ["property-watch", "data-context", "object-watch"]);
        public string? MainWindowTitle => null;

        public int LastDataContextNode { get; private set; }
        public int DataContextReleaseCount => Volatile.Read(ref _dataContextReleaseCount);
        public int PropertyReleaseCount => Volatile.Read(ref _propertyReleaseCount);
        public SemaphoreSlim DataContextSubscribed { get; } = new(0);
        public SemaphoreSlim PropertySubscribed { get; } = new(0);
        public AgentPropertyObservation? DataContextObservation { get; private set; }

        public WatchableViewModel AddViewModel(int nodeId)
        {
            var vm = new WatchableViewModel();
            _contexts[nodeId] = new WeakReference(vm);
            return vm;
        }

        public void AddContext(int nodeId, object context)
            => _contexts[nodeId] = new WeakReference(context);

        public void RecordDataContext(string oldValue, string newValue)
            => DataContextObservation!.Record(new("Scalar", "String", oldValue),
                new("Scalar", "String", newValue), "DataContext");

        public void EndDataContext(string reason) => DataContextObservation!.End(reason);

        public AgentPropertyObservation StartDataContextObservation(int nodeId)
        {
            LastDataContextNode = nodeId;
            var observation = new AgentPropertyObservation(nodeId, "DataContext",
                new("Scalar", "String", "Init"));
            observation.SetCleanup(() => Interlocked.Increment(ref _dataContextReleaseCount));
            DataContextObservation = observation;
            DataContextSubscribed.Release();
            return observation;
        }

        public AgentPropertyObservation StartPropertyWatch(AgentPropertyWatchRequest request)
        {
            var observation = new AgentPropertyObservation(request.NodeId, request.Property,
                new("Scalar", "String", "Alice"));
            observation.SetCleanup(() => Interlocked.Increment(ref _propertyReleaseCount));
            PropertySubscribed.Release();
            return observation;
        }

        public AgentFrameworkObject GetRuntimeObject(int nodeId) => new(GetContext(nodeId));

        public AgentFrameworkDataContext GetRuntimeDataContext(int nodeId)
        {
            var context = GetContext(nodeId);
            return new AgentFrameworkDataContext(new AgentFrameworkObject(context), context,
                "Control.DataContext",
                new AgentPropertyValueInfo(AgentDiagnosticValues.Unknown, AgentDiagnosticValues.Unknown,
                    AgentDiagnosticValues.Unknown, "Default"));
        }

        private object GetContext(int nodeId)
            => _contexts.TryGetValue(nodeId, out var weak) && weak.Target is { } target
                ? target
                : throw new AgentOperationException(AgentOutcome.Rejected, "该节点没有可读取的上下文。");

        public IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId) => [];
        public bool CanExecuteRuntimeCommand(ICommand command, object? parameter, object? target) => false;
        public void ExecuteRuntimeCommand(ICommand command, object? parameter, object? target)
            => throw new AgentOperationException(AgentOutcome.Unsupported, "测试目标不执行命令。");

        public Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(operation());
        }

        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }

    private sealed class WatchableViewModel : INotifyPropertyChanged
    {
        private PropertyChangedEventHandler? _handlers;
        private int _getterCalls;
        private int _addAttempts;
        private int _removeAttempts;
        private int _failNextAdds;
        private int _failNextRemoves;
        private int _attachThenThrowOnce;

        public int GetterCalls => Volatile.Read(ref _getterCalls);
        public int AddAttempts => Volatile.Read(ref _addAttempts);
        public int RemoveAttempts => Volatile.Read(ref _removeAttempts);
        public int ActiveHandlers => _handlers?.GetInvocationList().Length ?? 0;

        public string Name
        {
            get
            {
                Interlocked.Increment(ref _getterCalls);
                return "name";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add
            {
                Interlocked.Increment(ref _addAttempts);
                if (Volatile.Read(ref _failNextAdds) > 0)
                {
                    Interlocked.Decrement(ref _failNextAdds);
                    throw new InvalidOperationException("simulated add failure");
                }
                _handlers += value;
                if (Volatile.Read(ref _attachThenThrowOnce) > 0)
                {
                    Interlocked.Decrement(ref _attachThenThrowOnce);
                    throw new InvalidOperationException("simulated attach-then-throw");
                }
            }
            remove
            {
                Interlocked.Increment(ref _removeAttempts);
                if (Volatile.Read(ref _failNextRemoves) > 0)
                {
                    Interlocked.Decrement(ref _failNextRemoves);
                    throw new InvalidOperationException("simulated remove failure");
                }
                _handlers -= value;
            }
        }

        public void FailNextAdd() => Interlocked.Increment(ref _failNextAdds);
        public void FailNextRemove() => Interlocked.Increment(ref _failNextRemoves);
        public void AttachThenThrowOnce() => Interlocked.Increment(ref _attachThenThrowOnce);

        public void Raise(string? propertyName) => _handlers?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed class WatchableList : INotifyCollectionChanged
    {
        private NotifyCollectionChangedEventHandler? _handlers;
        private int _addAttempts;

        public int AddAttempts => Volatile.Read(ref _addAttempts);
        public int ActiveHandlers => _handlers?.GetInvocationList().Length ?? 0;

        public event NotifyCollectionChangedEventHandler? CollectionChanged
        {
            add
            {
                Interlocked.Increment(ref _addAttempts);
                _handlers += value;
            }
            remove => _handlers -= value;
        }

        public void RaiseAdd(params object[] items)
            => _handlers?.Invoke(this, new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Add, items.ToList(), 0));

        public void RaiseRemove(int count, int index)
        {
            var items = new List<object>();
            for (var i = 0; i < count; i++) items.Add(new object());
            _handlers?.Invoke(this, new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove, items, index));
        }

        public void RaiseReset()
            => _handlers?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>任何读取（属性/ToString）都抛出的元素：观察不得触碰集合条目。</summary>
    private sealed class PoisonItem
    {
        public string Secret => throw new InvalidOperationException("观察不得求值业务代码。");
        public override string ToString() => throw new InvalidOperationException("观察不得求值业务代码。");
    }
}
