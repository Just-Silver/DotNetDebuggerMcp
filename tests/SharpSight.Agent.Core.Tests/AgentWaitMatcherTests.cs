using SharpSight.Agent.Core;
using Xunit;

namespace SharpSight.Agent.Core.Tests;

/// <summary>
/// 等待采样定位匹配与 Text 响应预算：候选只带请求用到的身份字段，全部提供字段按「与」组合全等比较，
/// 不作子串/忽略大小写放宽；超预算文本不回传截断值（截断会把相等误判为不等）。
/// </summary>
public sealed class AgentWaitMatcherTests
{
    [Fact]
    public void 提供的定位字段按与组合且全等比较()
    {
        var candidate = new AgentWaitCandidate("saveButton", "保存", "已保存", "Button", "Ns.Controls.Button");

        Assert.True(AgentWaitMatcher.Matches(candidate,
            new AgentWaitSampleRequest("saveButton", "保存", null, null, null, null)));
        Assert.True(AgentWaitMatcher.Matches(candidate,
            new AgentWaitSampleRequest(null, null, "已保存", null, null, null)));

        // 「与」组合：任一提供字段失配即不命中。
        Assert.False(AgentWaitMatcher.Matches(candidate,
            new AgentWaitSampleRequest("saveButton", null, "未保存", null, null, null)));

        // 全等口径：不作子串放宽，也不忽略大小写。
        Assert.False(AgentWaitMatcher.Matches(candidate,
            new AgentWaitSampleRequest(null, "保存中", null, null, null, null)));
        Assert.False(AgentWaitMatcher.Matches(candidate,
            new AgentWaitSampleRequest("SaveButton", null, null, null, null, null)));
    }

    [Fact]
    public void Type按UIA风格名或完整类型名忽略大小写匹配()
    {
        var candidate = new AgentWaitCandidate(null, null, null, "Text", "Ns.Controls.TextBlock");

        Assert.True(AgentWaitMatcher.Matches(candidate,
            new AgentWaitSampleRequest(null, null, null, "text", null, null)));
        Assert.True(AgentWaitMatcher.Matches(candidate,
            new AgentWaitSampleRequest(null, null, null, "textblock", null, null)));
        Assert.False(AgentWaitMatcher.Matches(candidate,
            new AgentWaitSampleRequest(null, null, null, "TextBlock2", null, null)));
    }

    [Fact]
    public void 未提供的定位字段不参与比较()
    {
        var empty = new AgentWaitCandidate(null, null, null, null, null);

        Assert.True(AgentWaitMatcher.Matches(empty,
            new AgentWaitSampleRequest(null, null, null, null, null, null)));
        Assert.False(AgentWaitMatcher.Matches(empty,
            new AgentWaitSampleRequest("any", null, null, null, null, null)));
    }

    [Fact]
    public void Text标量在响应预算内原样返回()
    {
        var text = new string('a', AgentWaitProperties.MaxTextChars);

        var (state, value) = AgentWaitProperties.TextScalar(text);

        Assert.Equal(AgentWaitSampleStates.Read, state);
        Assert.Equal(text, value!.Value.GetString());
    }

    [Fact]
    public void Text标量超出响应预算时回TooLong且不携带值()
    {
        var (state, value) = AgentWaitProperties.TextScalar(new string('a', AgentWaitProperties.MaxTextChars + 1));

        Assert.Equal(AgentWaitSampleStates.TooLong, state);
        Assert.Null(value);
    }
}
