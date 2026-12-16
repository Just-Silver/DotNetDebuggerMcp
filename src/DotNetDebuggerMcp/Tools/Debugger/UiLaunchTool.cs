using DotNetDebuggerMcp.Services;
using ModelContextProtocol.Server;

using System.ComponentModel;

namespace DotNetDebuggerMcp.Tools.Debugger;

/// <summary>
/// 普通启动 WPF/Avalonia 应用并请求 Startup Hook 自动接入运行时 Agent（不附加 CLR 调试器）。
/// </summary>
[McpServerToolType]
public static class UiLaunchTool
{
    /// <summary>
    /// 普通启动应用并请求 Startup Hook 注入；返回 pid、工作目录与注入预检诊断。
    /// </summary>
    /// <param name="commandLine">目标可执行文件路径（可含参数；支持带引号路径与 dotnet &lt;dll&gt;）。</param>
    /// <param name="workingDirectory">目标进程工作目录（默认空=目标所在目录）。</param>
    /// <param name="environment">附加环境变量（KEY=VALUE 多行或分号分隔）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>中文结果提示或错误提示。</returns>
    [McpServerTool]
    [Description("启动 .NET 8+ WPF/Avalonia 应用并请求 Startup Hook 自动接入运行时 Agent（免改源码，不附加 CLR 调试器、不等待 Agent Ready、不自动 continue）。已通过 NuGet 显式接入的运行中应用直接用 ui_instances，无需重启。支持带引号的 apphost 路径与 `dotnet <dll>`，保留原参数/工作目录/环境变量，第三方 DOTNET_STARTUP_HOOKS 按原顺序保留。Hook 预检失败时应用仍会正常启动并返回诊断；启动后用 ui_instances 发现 Agent。需要同时调试 CLR 时改用 debug_launch(agent=true)。")]
    public static async Task<string> UiLaunch(
        [Description("目标可执行文件路径（可含参数；支持带引号路径与 dotnet <dll>），相对当前工作目录（必填）。")] string commandLine = "",
        [Description("目标进程工作目录（默认空=目标 exe/dll 所在目录，与 debug_launch 一致）。")] string workingDirectory = "",
        [Description("附加环境变量，KEY=VALUE 多行或分号分隔（默认空=继承 server 环境）。DOTNET_STARTUP_HOOKS 路径列表须单独一行，保留列表内分号。")] string environment = "",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return "请指定目标可执行文件路径（commandLine 必填）。";

        try
        {
            var result = await Task.Run(
                () => StartupAgentLaunch.LaunchApplication(
                    commandLine, workingDirectory, environment, StartupAgentLaunch.ResolveHookPath(), cancellationToken),
                cancellationToken);
            DebugSessionService.Manager.Actions.Log("ui_launch", $"{commandLine} wd={workingDirectory}", "ok");
            return $"已启动应用（未附加 CLR 调试）。目标 pid={result.ProcessId}：{commandLine}。工作目录：{result.WorkingDirectory}。"
                   + Environment.NewLine + result.InjectionText;
        }
        catch (OperationCanceledException)
        {
            return "启动应用已取消。";
        }
        catch (Exception ex)
        {
            DebugSessionService.Manager.Actions.Log("ui_launch", commandLine, $"fail: {ex.Message}");
            return $"启动应用失败：{ex.Message}";
        }
    }
}
