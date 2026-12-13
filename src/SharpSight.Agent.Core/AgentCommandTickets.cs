namespace SharpSight.Agent.Core;

internal sealed class AgentCommandTickets(string instanceId, TimeProvider? timeProvider = null)
{
    internal const int Capacity = 64;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private readonly string _prefix = instanceId + ":command:";
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<Guid, Ticket> _tickets = [];
    private bool _closed;

    public string? Prepare(AgentCommandInspectRequest request, AgentFrameworkCommand? source,
        object command, object? parameter, object? target, object? attachmentRoot, object? routingRoot, string mode)
    {
        var now = _clock.GetUtcNow();
        var ticket = new Ticket(request.NodeId, request.Reference, source?.Name,
            new Operand(source?.Owner), new Operand(command),
            mode == "control" ? new Operand(parameter, allowScalar: true) : null,
            new Operand(target), new Operand(attachmentRoot), new Operand(routingRoot),
            mode, request.ParameterReference, request.Scalar, now + Lifetime);
        lock (_tickets)
        {
            if (_closed) return null;
            foreach (var id in _tickets.Where(pair => pair.Value.ExpiresUtc <= now).Select(pair => pair.Key).ToArray())
                _tickets.Remove(id);
            if (_tickets.Count >= Capacity) return null;
            var key = Guid.NewGuid();
            _tickets.Add(key, ticket);
            return _prefix + key.ToString("N");
        }
    }

    public Ticket? Take(string? reference)
    {
        if (reference is null || reference.Length != _prefix.Length + 32
            || !reference.StartsWith(_prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(reference.AsSpan(_prefix.Length), "N", out var id))
            return null;
        lock (_tickets)
        {
            return _tickets.Remove(id, out var result) && result.ExpiresUtc > _clock.GetUtcNow() ? result : null;
        }
    }

    public void Close()
    {
        lock (_tickets)
        {
            _closed = true;
            _tickets.Clear();
        }
    }

    internal sealed record Ticket(int? NodeId, string? Reference, string? Name, Operand Owner, Operand Command,
        Operand? ControlParameter, Operand Target, Operand AttachmentRoot, Operand RoutingRoot, string Mode, string? ParameterReference,
        string? Scalar, DateTimeOffset ExpiresUtc);

    internal sealed class Operand(object? value, bool allowScalar = false)
    {
        private readonly bool _null = value is null;
        private readonly WeakReference<object>? _weak = value is null ? null : new(value);
        private readonly object? _scalar = allowScalar && IsKnownScalar(value) ? value : null;

        public bool IsSame(object? current)
            => current is null ? _null : _scalar is { } scalar ? ScalarMatches(scalar, current)
                : _weak is not null && _weak.TryGetTarget(out var expected) && ReferenceEquals(expected, current);

        private static bool ScalarMatches(object expected, object current)
            => (expected, current) switch
            {
                (float left, float right) => BitConverter.SingleToInt32Bits(left) == BitConverter.SingleToInt32Bits(right),
                (double left, double right) => BitConverter.DoubleToInt64Bits(left) == BitConverter.DoubleToInt64Bits(right),
                (decimal left, decimal right) => decimal.GetBits(left).AsSpan().SequenceEqual(decimal.GetBits(right)),
                (DateTime left, DateTime right) => left.ToBinary() == right.ToBinary(),
                (DateTimeOffset left, DateTimeOffset right) => left.EqualsExact(right),
                _ => expected.Equals(current),
            };

        private static bool IsKnownScalar(object? value)
            => value is bool or char or byte or sbyte or short or ushort or int or uint or long or ulong
                or float or double or decimal or DateTime or DateTimeOffset or TimeSpan or Guid or Enum;
    }
}
