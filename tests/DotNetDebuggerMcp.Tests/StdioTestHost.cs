using System.Diagnostics;
using System.Text;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 真实 stdio 子进程的公共定位：产品 server 与 SDK 合同宿主都以独立进程启动，stdin/stdout/stderr
/// 全部重定向、UTF-8 无 BOM，stdout 只允许出现 JSON-RPC 帧。
/// </summary>
internal static class StdioTestHost
{
    /// <summary>当前测试构建配置（取输出路径 bin 后的第一段）。</summary>
    internal static string BuildConfiguration { get; } = ResolveConfiguration();

    /// <summary>
    /// 产品 server 启动形态。优先用仓库固定路径的 Release 产物
    /// （<c>src/DotNetDebuggerMcp/bin/Release/net10.0-windows10.0.22621.0/DotNetDebuggerMcp.exe</c>），
    /// 仅当它缺失或早于测试输出副本时退回随测试构建复制的程序集，避免拿旧 exe 做验收。
    /// </summary>
    internal static (string Command, IReadOnlyList<string> Arguments) ServerHost()
    {
        var releaseExe = Path.Combine(
            TestDataPaths.RepositoryRoot, "src", "DotNetDebuggerMcp", "bin", "Release",
            "net10.0-windows10.0.22621.0", "DotNetDebuggerMcp.exe");
        var testOutputDll = Path.Combine(AppContext.BaseDirectory, "DotNetDebuggerMcp.dll");

        if (File.Exists(releaseExe) && (!File.Exists(testOutputDll)
            || File.GetLastWriteTimeUtc(releaseExe) >= File.GetLastWriteTimeUtc(testOutputDll)))
        {
            return (releaseExe, []);
        }

        if (File.Exists(testOutputDll)) return ("dotnet", [testOutputDll]);

        throw new FileNotFoundException(
            $"未找到产品 server：Release exe={releaseExe}，测试输出副本={testOutputDll}。请先构建宿主/测试项目。");
    }

    /// <summary>
    /// 合同宿主程序集：位于 Fixtures 工程的 bin/&lt;配置&gt;/net10.0/ 下（由测试项目的
    /// ProjectReference 保证先构建，不参与产品输出复制）。
    /// </summary>
    internal static string ContractHostDll()
    {
        var binRoot = Path.Combine(TestDataPaths.RepositoryRoot, "tests", "Fixtures", "SdkContractHost", "bin");
        var preferred = Path.Combine(binRoot, BuildConfiguration, "net10.0", "SdkContractHost.dll");
        if (File.Exists(preferred)) return preferred;

        if (Directory.Exists(binRoot))
        {
            var fallback = Directory.EnumerateFiles(binRoot, "SdkContractHost.dll", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Contains($"{Path.DirectorySeparatorChar}{BuildConfiguration}{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            if (fallback is not null) return fallback;
        }

        throw new FileNotFoundException(
            $"未找到 SDK 合同宿主（配置 {BuildConfiguration}）：{preferred}。请先构建 tests/DotNetDebuggerMcp.Tests（含 Fixtures/SdkContractHost 的 ProjectReference）。");
    }

    /// <summary>按已解析的启动形态创建重定向的 <see cref="ProcessStartInfo"/>。</summary>
    internal static ProcessStartInfo Start(string command, IReadOnlyList<string> arguments)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var startInfo = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    /// <summary>产品 server 子进程（携带可选命令行参数）。</summary>
    internal static ProcessStartInfo ServerStart(params string[] arguments)
    {
        var (command, baseArguments) = ServerHost();
        return Start(command, [.. baseArguments, .. arguments]);
    }

    /// <summary>合同宿主子进程：<c>dotnet &lt;dll&gt;</c>。</summary>
    internal static ProcessStartInfo ContractHostStart() => Start("dotnet", [ContractHostDll()]);

    private static string ResolveConfiguration()
    {
        // .../<repo>/tests/DotNetDebuggerMcp.Tests/bin/<配置>/net10.0-windows...
        var segments = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar);
        var binIndex = Array.LastIndexOf(segments, "bin");
        return binIndex >= 0 && binIndex + 1 < segments.Length ? segments[binIndex + 1] : "Debug";
    }
}
