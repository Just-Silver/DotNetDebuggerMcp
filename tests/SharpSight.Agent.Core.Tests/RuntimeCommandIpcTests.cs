using System.IO.Pipes;
using System.Windows.Input;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

public sealed class RuntimeCommandIpcTests
{
    [Fact]
    public async Task DiscoveringActualCommandNeverQueriesBusinessCodeAndTicketExecutesOnlyOnce()
    {
        await using var fixture = await Fixture.StartAsync();
        var command = fixture.Target.Command;
        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        var info = Assert.Single(result.Commands);
        Assert.NotNull(info.Command.Reference);
        Assert.Equal("fixture-parameter", info.Parameter.Value.Value);
        Assert.Equal(nameof(ICommand.CanExecute), info.CanExecuteMethod?.Name);
        Assert.Equal(nameof(ICommand.Execute), info.ExecuteMethod?.Name);
        Assert.Equal(command.GetType().Module.ModuleVersionId, Guid.Parse(info.ExecuteMethod!.Mvid!));
        Assert.NotNull(result.Ticket);
        Assert.Equal(0, command.Queries);
        Assert.Equal(0, command.Executions);

        var executed = await fixture.ExecuteAsync(result.Ticket!);
        Assert.Equal("ExecuteReturned", executed.Stage);
        Assert.Equal(AgentOutcome.Dispatched, executed.Outcome);
        Assert.Equal("fixture-parameter", command.LastParameter);
        Assert.Equal(1, command.Executions);

        var replay = await fixture.ExecuteAsync(result.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, replay.Outcome);
        Assert.Equal(1, command.Queries);
        Assert.Equal(1, command.Executions);
    }

    [Fact]
    public async Task ChangedControlParameterInvalidatesThePreparedExecution()
    {
        await using var fixture = await Fixture.StartAsync();
        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        fixture.Target.Parameter = "replacement";
        var executed = await fixture.ExecuteAsync(result.Ticket!);
        Assert.Equal("AssociationChanged", executed.Stage);
        Assert.Equal(0, fixture.Target.Command.Queries);
        Assert.Equal(0, fixture.Target.Command.Executions);
    }

    [Fact]
    public async Task RouteChangedByCanExecuteRejectsExecutionWithoutCallingTheOldRoute()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Target.Route = new object();
        var command = fixture.Target.Command;
        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        command.OnQuery = () => fixture.Target.Route = new object();
        var execution = await fixture.ExecuteAsync(result.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, execution.Outcome);
        Assert.Equal("AssociationChanged", execution.Stage);
        Assert.Equal(1, command.Queries);
        Assert.Equal(0, command.Executions);
    }

    [Fact]
    public async Task FreshBoxingOfTheSameFrameworkScalarDoesNotInvalidateAParameter()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Target.UseBoxedParameter = true;
        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        Assert.Equal("ExecuteReturned", (await fixture.ExecuteAsync(result.Ticket!)).Stage);
        Assert.Equal(42, fixture.Target.Command.LastParameter);
    }

    [Fact]
    public async Task UnknownSlotParameterIsNotSubstitutedWithNull()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Target.ParameterKnown = false;
        var inspection = await fixture.InspectAsync(new(NodeId: 1));
        Assert.Equal("Unknown", Assert.Single(inspection.Commands).Parameter.Value.Kind);
        var failure = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.InspectAsync(new(NodeId: 1, CanExecute: true, PrepareExecution: true)));
        Assert.Equal(AgentOutcome.Rejected, failure.Outcome);
        Assert.Equal(0, fixture.Target.Command.Queries);
        Assert.Equal(0, fixture.Target.Command.Executions);
    }

    [Fact]
    public async Task ExplicitNullCanBeQueriedWithoutExecutingAndRefusalIsHonored()
    {
        await using var fixture = await Fixture.StartAsync();
        var command = fixture.Target.Command;
        command.Allowed = false;
        var result = await fixture.InspectAsync(new(NodeId: 1, CanExecute: true, ParameterMode: "null", PrepareExecution: true));
        Assert.False(result.CanExecute);
        Assert.Equal("ExplicitNull", result.ParameterEvidence);
        Assert.Null(command.LastParameter);
        Assert.Equal(1, command.Queries);
        Assert.Equal(0, command.Executions);

        var rejected = await fixture.ExecuteAsync(result.Ticket!);
        Assert.Equal("CanExecuteRejected", rejected.Stage);
        Assert.False(rejected.CanExecute);
        Assert.Equal(2, command.Queries);
        Assert.Equal(0, command.Executions);
    }

    [Fact]
    public async Task DirectCommandRequiresAnExplicitParameterDecisionAndRejectsAnotherInstance()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var other = await Fixture.StartAsync();
        var discovered = await fixture.InspectAsync(new(NodeId: 1));
        var reference = Assert.Single(discovered.Commands).Command.Reference!;
        var direct = await fixture.InspectAsync(new(Reference: reference));
        Assert.Equal("Unknown", direct.ParameterEvidence);
        Assert.Null(direct.CanExecute);

        var omitted = await Assert.ThrowsAsync<AgentCallException>(() =>
            fixture.InspectAsync(new(Reference: reference, PrepareExecution: true)));
        Assert.Equal(AgentOutcome.Rejected, omitted.Outcome);
        var prepared = await fixture.InspectAsync(new(Reference: reference, ParameterMode: "none", PrepareExecution: true));
        Assert.Equal("ExplicitNoArgument", prepared.ParameterEvidence);
        Assert.Equal(AgentOutcome.NotExecuted, (await other.ExecuteAsync(prepared.Ticket!)).Outcome);
        Assert.Equal(0, other.Target.Command.Executions);
        Assert.Equal("ExecuteReturned", (await fixture.ExecuteAsync(prepared.Ticket!)).Stage);
        Assert.Null(fixture.Target.Command.LastParameter);
    }

    [Fact]
    public async Task ControlParameterIsReportedAsObservableScalar()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Target.Parameter = "fixture-private-data";
        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        var parameter = Assert.Single(result.Commands).Parameter;
        Assert.Equal("Scalar", parameter.Value.Kind);
        Assert.Equal("fixture-private-data", parameter.Value.Value);
        Assert.Null(parameter.Reference);
        Assert.Contains("fixture-private-data", AgentJson.Serialize(result));
        Assert.Equal("ExecuteReturned", (await fixture.ExecuteAsync(result.Ticket!)).Stage);
        Assert.Equal("fixture-private-data", fixture.Target.Command.LastParameter);
    }

    [Fact]
    public async Task ExecuteFailureReportsTypeAndMessageAndKeepsTheConsumedTicket()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Target.Command.ThrowOnExecute = true;
        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        var failed = await fixture.ExecuteAsync(result.Ticket!);
        Assert.Equal("ExecuteThrew", failed.Stage);
        Assert.Equal(nameof(InvalidOperationException), failed.FailureType);
        Assert.Equal("phase02-secret-probe", failed.FailureMessage);
        Assert.Equal(AgentOutcome.NotExecuted, (await fixture.ExecuteAsync(result.Ticket!)).Outcome);
        Assert.Equal(1, fixture.Target.Command.Executions);
    }

    [Fact]
    public async Task OverriddenMessageGetterIsNotReadForAnExecutionFailure()
    {
        OverridingMessageException.Reads = 0;
        await using var fixture = await Fixture.StartAsync();
        fixture.Target.Command.ExecuteException = new OverridingMessageException();
        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));

        var failed = await fixture.ExecuteAsync(result.Ticket!);

        Assert.Equal("ExecuteThrew", failed.Stage);
        Assert.Equal(nameof(OverridingMessageException), failed.FailureType);
        Assert.Null(failed.FailureMessage);
        Assert.Equal(0, OverridingMessageException.Reads);
    }

    [Fact]
    public async Task AFullPreparationBudgetRecoversWhenATicketIsConsumed()
    {
        await using var fixture = await Fixture.StartAsync();
        var firstTicket = default(string);
        for (var index = 0; index < 64; index++)
        {
            var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
            var ticket = Assert.IsType<string>(result.Ticket);
            firstTicket ??= ticket;
        }

        var full = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        Assert.Null(full.Ticket);
        Assert.Equal("PreparationUnavailable", full.QueryOutcome);
        Assert.Equal(0, fixture.Target.Command.Queries);
        Assert.Equal("ExecuteReturned", (await fixture.ExecuteAsync(firstTicket!)).Stage);
        Assert.NotNull((await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true))).Ticket);
    }

    [Fact]
    public async Task WaitTimeoutDoesNotClaimExecutionFinishedAndReplayDoesNotRunTheCommandAgain()
    {
        await using var fixture = await Fixture.StartAsync();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Target.Command.OnExecute = () =>
        {
            entered.SetResult();
            try { Assert.True(release.Wait(TimeSpan.FromSeconds(10))); }
            finally { done.SetResult(); }
        };
        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        try
        {
            var call = fixture.ExecuteAsync(result.Ticket!, timeoutSeconds: 2);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var error = await Assert.ThrowsAsync<AgentCallException>(() => call);
            Assert.Equal(AgentOutcome.OutcomeUnknown, error.Outcome);
            Assert.False(done.Task.IsCompleted);
            Assert.Equal(AgentOutcome.NotExecuted, (await fixture.ExecuteAsync(result.Ticket!)).Outcome);
            Assert.Equal(1, fixture.Target.Command.Executions);
        }
        finally
        {
            release.Set();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ServerDeadlineBeforeDispatchLeavesTheCommandUnexecutedAndTheTicketUsable()
    {
        await using var fixture = await Fixture.StartAsync();
        var inspection = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Target.DispatchBarrier = blocked.Task;
        var terminal = await fixture.ExecuteOverOpenPipeAsync(inspection.Ticket!);
        Assert.Equal(AgentOutcome.NotExecuted, terminal.Status);
        Assert.Equal(0, fixture.Target.Command.Queries);
        Assert.Equal(0, fixture.Target.Command.Executions);
        blocked.SetResult();
        Assert.Equal("ExecuteReturned", (await fixture.ExecuteAsync(inspection.Ticket!)).Stage);
    }

    [Fact]
    public async Task ExecuteReturnedWhileBusinessWorkIsStillPending()
    {
        await using var fixture = await Fixture.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? business = null;
        var state = 0;
        fixture.Target.Command.OnExecute = () => business = CompleteBusinessAsync();

        var result = await fixture.InspectAsync(new(NodeId: 1, PrepareExecution: true));
        var executed = await fixture.ExecuteAsync(result.Ticket!);
        Assert.Equal("ExecuteReturned", executed.Stage);
        Assert.NotNull(business);
        Assert.False(business.IsCompleted);
        Assert.Equal(0, state);
        release.SetResult();
        await business.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, state);

        async Task CompleteBusinessAsync()
        {
            await release.Task;
            state++;
        }
    }

    private sealed class Fixture(AgentServer server, TestTarget target, string directory) : IAsyncDisposable
    {
        public TestTarget Target { get; } = target;

        public static async Task<Fixture> StartAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "phase02-command-" + Guid.NewGuid().ToString("N"));
            var target = new TestTarget();
            var server = await AgentServer.StartAsync(target, new()
            {
                DiscoveryDirectory = directory,
                PipeName = "phase02-command-" + Guid.NewGuid().ToString("N"),
            }, TestContext.Current.CancellationToken);
            return new(server, target, directory);
        }

        public Task<AgentCommandInspectResult> InspectAsync(AgentCommandInspectRequest request)
            => AgentClient.InvokeAsync<AgentCommandInspectResult>(server.Instance, "command-inspect",
                request, 5, TestContext.Current.CancellationToken);

        public Task<AgentCommandExecutionResult> ExecuteAsync(string ticket, int timeoutSeconds = 5)
            => AgentClient.InvokeAsync<AgentCommandExecutionResult>(server.Instance, "command-execute",
                new AgentCommandExecuteRequest(ticket), timeoutSeconds, TestContext.Current.CancellationToken);

        public async Task<AgentWireResponse> ExecuteOverOpenPipeAsync(string ticket)
        {
            var ct = TestContext.Current.CancellationToken;
            await using var pipe = new NamedPipeClientStream(".", server.Instance.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000, ct);
            using var reader = new StreamReader(pipe);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true };
            await writer.WriteLineAsync(AgentJson.Serialize(new AgentHello(server.Instance.Token, AgentProtocol.Version)));
            Assert.True(AgentJson.Deserialize<AgentHelloResult>(await ReadLineAsync()).Ok);
            var request = new AgentWireRequest(Guid.NewGuid().ToString("N"), AgentProtocol.MethodCommandExecute,
                AgentJson.ToElement(new AgentCommandExecuteRequest(ticket)), DateTime.UtcNow.AddSeconds(2).Ticks);
            await writer.WriteLineAsync(AgentJson.Serialize(request));
            var started = AgentJson.Deserialize<AgentWireResponse>(await ReadLineAsync());
            Assert.Equal(AgentOutcome.Started, started.Status);
            return AgentJson.Deserialize<AgentWireResponse>(await ReadLineAsync());

            async Task<string> ReadLineAsync()
                => Assert.IsType<string>(await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(8), ct));
        }

        public async ValueTask DisposeAsync()
        {
            await server.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class TestTarget : IAgentTarget, IAgentRuntimeInspectionTarget
    {
        public CountingCommand Command { get; } = new();
        public object? Parameter { get; set; } = "fixture-parameter";
        public object? Route { get; set; }
        public bool ParameterKnown { get; set; } = true;
        public bool UseBoxedParameter { get; set; }
        public Task DispatchBarrier { get; set; } = Task.CompletedTask;
        public AgentCapabilities Capabilities { get; } = new("RuntimeFixture", "1", "1", ["command-inspect", "command-execute"]);
        public string MainWindowTitle => "RuntimeFixture";
        public async Task<T> RunOnUiAsync<T>(Func<T> operation, DateTime deadlineUtc, CancellationToken cancellationToken)
        {
            await DispatchBarrier.WaitAsync(cancellationToken);
            return operation();
        }
        public IReadOnlyList<AgentFrameworkCommand> GetRuntimeCommands(int nodeId)
            => [new("Command", this, Command, UseBoxedParameter ? (object)42 : Parameter,
                Route, "Fixture", "ICommand", ParameterKnown)];
        public bool CanExecuteRuntimeCommand(ICommand command, object? parameter, object? target) => command.CanExecute(parameter);
        public void ExecuteRuntimeCommand(ICommand command, object? parameter, object? target) => command.Execute(parameter);
        public AgentFrameworkObject GetRuntimeObject(int nodeId) => throw new NotSupportedException();
        public AgentFrameworkDataContext GetRuntimeDataContext(int nodeId) => throw new NotSupportedException();
        public AgentPropertyObservation StartDataContextObservation(int nodeId) => throw new NotSupportedException();
        public AgentFindResult Find(AgentFindRequest request) => throw new NotSupportedException();
        public AgentActionResult Action(AgentActionRequest request) => throw new NotSupportedException();
        public AgentInputResult Input(AgentInputRequest request) => throw new NotSupportedException();
        public AgentGetResult Get(AgentGetRequest request) => throw new NotSupportedException();
        public AgentScreenshotResult Screenshot(AgentScreenshotRequest request) => throw new NotSupportedException();
    }

    private sealed class CountingCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool Allowed { get; set; } = true;
        public bool ThrowOnExecute { get; set; }
        public Exception? ExecuteException { get; set; }
        public Action? OnExecute { get; set; }
        public Action? OnQuery { get; set; }
        public int Queries { get; private set; }
        public int Executions { get; private set; }
        public object? LastParameter { get; private set; }

        public bool CanExecute(object? parameter)
        {
            LastParameter = parameter;
            Queries++;
            OnQuery?.Invoke();
            return Allowed;
        }

        public void Execute(object? parameter)
        {
            LastParameter = parameter;
            Executions++;
            if (ExecuteException is not null) throw ExecuteException;
            if (ThrowOnExecute) throw new InvalidOperationException("phase02-secret-probe");
            OnExecute?.Invoke();
        }
    }

    /// <summary>覆写 Message 的应用异常：读取它等于隐式执行应用 getter。</summary>
    private sealed class OverridingMessageException : Exception
    {
        public static int Reads;

        public override string Message
        {
            get
            {
                Reads++;
                return "overridden-secret";
            }
        }
    }
}
