using DotNetDebugger.Engine.Engine;
using DotNetDebugger.Engine.Models;
using Xunit;

namespace DotNetDebugger.Engine.Tests;

/// <summary>
/// 事件汇接入（纯内存）：接入前事件进无界 Channel 可回放；接入后引导事件只回放一次，
/// 新事件只走 sink 不再写入 Channel——否则无 Channel 消费者时所有后续 payload 被永久持有。
/// </summary>
public sealed class EventSinkTests
{
    [Fact]
    public void AttachEventSink_引导事件只回放一次_此后事件只走汇不再写入channel()
    {
        var core = new DebugEngineCore();
        core.Log("info", "引导1");
        core.Log("info", "引导2");

        // 接入前：事件在 channel 中可回放
        var sink = new List<DebugEvent>();
        core.AttachEventSink(sink.Add);
        Assert.Equal(new[] { "引导1", "引导2" },
            sink.Select(e => Assert.IsType<EngineLogPayload>(e.Payload).Message));

        // 接入后：新事件只走 sink，不再写入 channel（无消费者也不累积 payload）
        core.Log("info", "接入后");
        Assert.Equal(3, sink.Count);
        Assert.False(core.Events.TryRead(out _), "接入 sink 后事件不得再写入 channel");

        // 回放一次性：channel 已排空，二次接入的新汇拿不到引导事件
        var sink2 = new List<DebugEvent>();
        core.AttachEventSink(sink2.Add);
        Assert.Empty(sink2);

        // 此后事件只走当前汇，旧汇不再收到
        core.Log("info", "第二次接入后");
        Assert.Single(sink2);
        Assert.Equal(3, sink.Count);
        Assert.False(core.Events.TryRead(out _));
    }

    [Fact]
    public void 未接入事件汇时事件走channel供回放()
    {
        var core = new DebugEngineCore();
        core.Log("info", "缓冲1");
        core.Log("info", "缓冲2");

        Assert.True(core.Events.TryRead(out var first));
        Assert.Equal("缓冲1", Assert.IsType<EngineLogPayload>(first.Payload).Message);
        Assert.True(core.Events.TryRead(out var second));
        Assert.Equal("缓冲2", Assert.IsType<EngineLogPayload>(second.Payload).Message);
        Assert.False(core.Events.TryRead(out _));
    }
}
