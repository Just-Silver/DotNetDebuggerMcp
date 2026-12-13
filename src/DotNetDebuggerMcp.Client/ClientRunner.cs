using System.Diagnostics;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace DotNetDebuggerMcp.Client;

/// <summary>
/// 端到端验证执行器：连接 MCP server、列出工具、逐个执行场景，按断言字段判定 PASS/FAIL 并统计失败数。
/// </summary>
public sealed class ClientRunner : IAsyncDisposable
{
    private readonly McpClient _mcp;

    private ClientRunner(McpClient mcp) => _mcp = mcp;

    public ValueTask DisposeAsync() => _mcp.DisposeAsync();

    /// <summary>
    /// 累计未通过场景数（含 ListToolsAsync 断言失败）；成功场景不计。
    /// </summary>
    public int Failures { get; private set; }

    /// <summary>
    /// 先显式以 Release 构建 server（构建诊断由本进程接走，绝不混入 server 的 stdio stdout），
    /// 再以 <c>dotnet &lt;dll&gt;</c> 启动已构建程序集并建立 stdio 连接。
    /// </summary>
    /// <param name="serverProject">server 项目文件路径。</param>
    /// <returns>执行器实例。</returns>
    public static async Task<ClientRunner> ConnectAsync(string serverProject)
    {
        var serverDll = await BuildAndResolveServerAsync(serverProject);
        var transport = new StdioClientTransport(new()
        {
            Name = "DotNetDebuggerMcp test client",
            Command = "dotnet",
            Arguments = [serverDll],
        });
        var mcp = await McpClient.CreateAsync(transport);
        Console.WriteLine($"=== ServerInstructions: {mcp.ServerInstructions} ===");
        return new ClientRunner(mcp);
    }

    /// <summary>
    /// Release 构建 server 并解析产物路径。旧实现用 <c>dotnet run</c> 起 stdio，
    /// 构建日志可能混入 server stdout 而撕坏协议帧；这里把构建与运行彻底分开。
    /// </summary>
    private static async Task<string> BuildAndResolveServerAsync(string serverProject)
    {
        Console.WriteLine($"=== BUILD {serverProject} (Release) ===");
        var buildOutput = await RunDotnetAsync(
            ["build", serverProject, "-c", "Release", "--nologo", "-v:q"]);
        if (buildOutput.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"server Release 构建失败（退出码 {buildOutput.ExitCode}）：{Environment.NewLine}{buildOutput.Output}");
        }

        // 由项目自身求值 TargetPath（TFM 含平台标签），不手写输出目录。
        var target = await RunDotnetAsync(
            ["msbuild", serverProject, "-getProperty:TargetPath", "-p:Configuration=Release", "-nologo"]);
        var targetPath = target.Output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        if (target.ExitCode != 0 || string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
        {
            throw new InvalidOperationException(
                $"无法解析 server 构建产物（退出码 {target.ExitCode}，TargetPath={targetPath}）：{Environment.NewLine}{target.Output}");
        }

        Console.WriteLine($"=== SERVER {targetPath} ===");
        return targetPath;
    }

    /// <summary>运行 dotnet 子命令并完整接走 stdout/stderr（避免污染 MCP stdio 或丢失诊断）。</summary>
    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(string[] arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动 dotnet {string.Join(' ', arguments)}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + (await stderr).Trim());
    }

    /// <summary>
    /// 打印 server 暴露的工具列表，并断言工具数量及关键工具名；不满足时计入失败数。
    /// </summary>
    public async Task ListToolsAsync()
    {
        Console.WriteLine("=== TOOLS ===");
        var tools = await _mcp.ListToolsAsync();
        foreach (var tool in tools) Console.WriteLine($"- {tool.Name}");

        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var pass = tools.Count >= 13
            && names.Contains("decompile")
            && names.Contains("decompile_member")
            && names.Contains("decompile_il")
            && names.Contains("list_types")
            && names.Contains("decompile_to_dir")
            && names.Contains("signature")
            && names.Contains("hierarchy")
            && names.Contains("dependencies")
            && names.Contains("call_edges")
            && names.Contains("call_sequence")
            && names.Contains("assembly_info")
            && names.Contains("search_literals")
            && names.Contains("field_access");
        if (pass)
        {
            Console.WriteLine("[PASS] 工具数量 >= 13 且含 decompile/decompile_member/decompile_il/list_types/decompile_to_dir/signature/hierarchy/dependencies/call_edges/call_sequence/assembly_info/search_literals/field_access");
        }
        else
        {
            Console.WriteLine($"[FAIL] 工具列表不完整：共 {tools.Count} 个：{string.Join(", ", names)}");
            Failures++;
        }
    }

    /// <summary>
    /// 按顺序执行全部验证场景，每个场景由断言字段判定 PASS/FAIL。
    /// </summary>
    /// <param name="cases">场景集合。</param>
    public async Task RunAsync(IEnumerable<ToolCallCase> cases)
    {
        foreach (var c in cases) await CallAsync(c);
    }

    /// <summary>
    /// 截取文本前 200 字符用于错误提示，避免刷屏。
    /// </summary>
    /// <param name="text">完整结果文本。</param>
    /// <returns>截断后的预览文本。</returns>
    private static string Preview(string text)
        => text.Length <= 200 ? text : text[..200] + "...";

    /// <summary>
    /// 执行单个场景：调用工具、提取文本结果、按断言字段检查并打印 PASS/FAIL。
    /// </summary>
    /// <param name="c">场景定义。</param>
    /// <returns>断言通过返回 true。</returns>
    private async Task<bool> CallAsync(ToolCallCase c)
    {
        Console.WriteLine($"{Environment.NewLine}=== CALL {c.Tool}：{c.Label} ===");
        var result = await _mcp.CallToolAsync(c.Tool, c.Args, cancellationToken: CancellationToken.None);

        // 提取文本块结果；非文本块（如图片）只打印类型名
        var textBlocks = result.Content.OfType<TextContentBlock>().ToList();
        foreach (var block in result.Content)
        {
            if (block is not TextContentBlock) Console.WriteLine($"({block.GetType().Name})");
        }
        var text = string.Join(Environment.NewLine, textBlocks.Select(b => b.Text));

        // 断言：ExpectSuccess 为 true 时要求 IsError 不为 true。错误提示场景（ExpectSuccess=false）
        // 只要求结果确实表达了失败（由 ExpectedContains 校验中文提示）；业务失败最终可由中文提示文本
        // 或 IsError 表达，不再强制「IsError 恒为 false」，避免与 Results 的错误边界演进冲突。
        var pass = true;
        if (c.ExpectSuccess && result.IsError == true)
        {
            pass = false;
            Console.WriteLine("[FAIL] 预期成功，但调用结果被标记为错误（IsError=true）。");
        }
        if (!c.ExpectSuccess && !result.IsError.GetValueOrDefault()
            && (c.ExpectedContains is null || !text.Contains(c.ExpectedContains, StringComparison.Ordinal)))
        {
            pass = false;
            Console.WriteLine("[FAIL] 预期失败，但结果既未标记 IsError，也未包含预期错误提示。");
        }
        if (c.ExpectedContains is not null && !text.Contains(c.ExpectedContains, StringComparison.Ordinal))
        {
            pass = false;
            Console.WriteLine($"[FAIL] 预期包含 \"{c.ExpectedContains}\"；实际（前 200 字符）：{Preview(text)}");
        }
        if (c.MustNotContain is not null && text.Contains(c.MustNotContain, StringComparison.Ordinal))
        {
            pass = false;
            Console.WriteLine($"[FAIL] 不应包含 \"{c.MustNotContain}\"；实际（前 200 字符）：{Preview(text)}");
        }

        // 打印调用结果文本，便于人工核对
        if (!string.IsNullOrEmpty(text)) Console.WriteLine(text);

        Console.WriteLine(pass ? "[PASS]" : "[FAIL]");
        if (!pass) Failures++;
        return pass;
    }
}
