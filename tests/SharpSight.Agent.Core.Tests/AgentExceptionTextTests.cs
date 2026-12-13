using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>异常消息读取边界：应用覆写 Message 时不得隐式执行应用 getter，读到的消息有界。</summary>
public sealed class AgentExceptionTextTests
{
    [Fact]
    public void 框架异常给出类型与消息()
        => Assert.Equal("InvalidOperationException: boom",
            AgentExceptionText.Format(new InvalidOperationException("boom")));

    [Fact]
    public void 覆写消息的异常不被读取()
    {
        OverridingMessageException.Reads = 0;

        Assert.Equal(nameof(OverridingMessageException), AgentExceptionText.Format(new OverridingMessageException()));

        Assert.Equal(0, OverridingMessageException.Reads);
    }

    [Fact]
    public void 空消息只报类型()
        => Assert.Equal(nameof(Exception), AgentExceptionText.Format(new Exception("")));

    [Fact]
    public void 超长消息被有界截断()
    {
        var message = AgentExceptionText.TryReadMessage(
            new InvalidOperationException(new string('x', AgentExceptionText.MaxMessageChars + 100)))!;

        Assert.Equal(AgentExceptionText.MaxMessageChars + 1, message.Length);
        Assert.EndsWith("…", message);
    }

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
