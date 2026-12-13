/// <summary>
/// 预检正样本：本程序集包含 CoreLib 约定的全局类型 <c>StartupHook</c> 与 <c>static void Initialize()</c>，
/// 供 <see cref="DotNetDebuggerMcp.Tests.StartupAgentLaunchTests"/> 读取自身元数据验证 PE/类型/入口校验，不参与实际启动。
/// </summary>
public static class StartupHook
{
    public static void Initialize() { }
}
