using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Raw;
using SharpSight.Agent.Core;

namespace SharpSight.Agent.Avalonia;

public sealed partial class AvaloniaAgentTarget
{
    /// <summary>仅派发一个有坐标的原生滚轮路由事件，不经过平台设备或原始输入管理器。</summary>
    public AgentWheelEventResult WheelEvent(AgentWheelEventRequest request)
    {
        if (request.Anchor is null || request.ExpectedHitNodeId <= 0
            || !AgentWheelEventRequest.IsValidDelta(request.DeltaX, request.DeltaY))
            throw new AgentOperationException(AgentOutcome.Rejected, "需要有效锚点、预期命中节点及非零的 [-100,100] 滚轮增量。");

        var (root, point, hit) = ResolvePoint(request.Anchor);
        var rootId = _registry.IdOf(root);
        if (hit is not { IsEffectivelyEnabled: true })
            return new(rootId, null, AgentOutcome.Rejected);
        var hitId = _registry.IdOf(hit);
        if (hitId != request.ExpectedHitNodeId)
            return new(rootId, hitId, AgentOutcome.Rejected);
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, false);
        var arguments = new PointerWheelEventArgs(hit, pointer, root, point, unchecked((ulong)Environment.TickCount64),
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None,
            new Vector(request.DeltaX, request.DeltaY));
        hit.RaiseEvent(arguments);
        return new(rootId, hitId, AgentOutcome.Dispatched);
    }
}
