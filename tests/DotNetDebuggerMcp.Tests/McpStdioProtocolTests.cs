using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace DotNetDebuggerMcp.Tests;

/// <summary>
/// 真实 stdio 协议面：直接按行读产品进程 stdout（不经 SDK 客户端），验证
/// stdout 只承载 JSON-RPC 帧（日志必须走 stderr）、能力族开关已彻底移除，以及新版 SDK 的协议协商。
/// </summary>
public sealed class McpStdioProtocolTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task 真实stdio_stdout仅承载协议帧_工具目录完整()
    {
        await using var session = RawStdioSession.Start();

        var init = await session.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "phase-08-stdio", ["version"] = "1" },
        });
        var initResult = Session.Result(init);
        Assert.Equal("2025-11-25", (string?)initResult["protocolVersion"]);
        Assert.NotNull(initResult["capabilities"]?["tools"]);

        // 握手简介不再按能力族裁剪：四族触发条件与工具前缀恒在。
        var instructions = (string?)initResult["instructions"];
        Assert.False(string.IsNullOrWhiteSpace(instructions));
        foreach (var token in new[] { "## 服务器简介", "## 何时使用", "## 使用约定", "debug_attach", "ui_find", "screenshot" })
            Assert.Contains(token, instructions);

        await session.NotifyAsync("notifications/initialized");

        var tools = await ListToolsAsync(session);
        foreach (var name in new[] { "decompile", "list_types", "debug_launch", "debug_wait", "ui_instances", "ui_find", "screenshot" })
            Assert.Contains(name, tools);

        // 一次真实工具调用：无参元数据工具，验证 stdout 结果帧与内容。
        var call = await session.RequestAsync("tools/call", new JsonObject
        {
            ["name"] = "cache_stats",
            ["arguments"] = new JsonObject(),
        });
        var callResult = Session.Result(call);
        Assert.True(callResult["content"] is JsonArray { Count: > 0 });
        Assert.NotEqual(true, (bool?)callResult["isError"]);

        foreach (var operation in new[] { "debug_launch", "debug_attach", "debug_session", "debug_set" })
        {
            var missing = await session.RequestAsync("tools/call", new JsonObject
            {
                ["name"] = operation,
                ["arguments"] = new JsonObject(),
            });
            Assert.True((bool?)Session.Result(missing)["isError"], operation);
        }

        // 未知工具是协议错误（JSON-RPC error），不是 IsError 工具结果。
        var unknown = await session.RequestAsync("tools/call", new JsonObject
        {
            ["name"] = "phase_08_unknown_tool",
            ["arguments"] = new JsonObject(),
        });
        Assert.Null(unknown["result"]);
        Assert.Equal(-32602, (int?)unknown["error"]?["code"]);

        // stdin EOF 后进程应正常退出；期间 stdout 每一行都已被断言为 JSON-RPC 2.0 帧。
        var exitCode = await session.CloseAsync();
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task 能力族环境变量_不再裁剪工具面()
    {
        // 旧的 DOTNETDEBUGGERMCP_FEATURES=decompile 白名单会让调试/UI/截图族整体消失；
        // 移除服务端裁剪后该变量必须被无条件忽略。
        await using var session = RawStdioSession.Start(
            new Dictionary<string, string?> { ["DOTNETDEBUGGERMCP_FEATURES"] = "decompile" });

        await InitializeAsync(session);
        var tools = await ListToolsAsync(session);

        foreach (var name in new[] { "debug_launch", "ui_find", "screenshot" })
            Assert.Contains(name, tools);
        Assert.Equal(0, await session.CloseAsync());
    }

    [Fact]
    public async Task features启动参数_已移除()
    {
        // 服务端能力族开关连同启动参数整体移除：旧参数必须被当作未知选项拒绝，而不是静默接受。
        using var process = Process.Start(StdioTestHost.ServerStart("--features=decompile"))!;
        try
        {
            // 并发排空 stderr 再等退出：解析失败不会阻塞，但若参数被静默接受则必须按超时失败而不是挂死。
            var stderrTask = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(ExitTimeout, TestContext.Current.CancellationToken);
            var stderr = await stderrTask;
            Assert.NotEqual(0, process.ExitCode);
            // 解析错误统一走 Program 的中文兜底提示（McMaster 原文含英文选项名，不断言其措辞）。
            Assert.Contains("参数不完整或用法错误", stderr);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task 最新协议修订_可经server_discover协商()
    {
        await using var session = RawStdioSession.Start();

        // SEP-2575：server/discover 取代 initialize 握手，请求必须携带 per-request _meta。
        var discover = await session.RequestAsync("server/discover", new JsonObject
        {
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject
                {
                    ["name"] = "phase-08-stdio",
                    ["version"] = "1",
                },
            },
        });

        Assert.Null(discover["error"]);
        var result = Session.Result(discover);
        var supported = result["supportedVersions"]!.AsArray().Select(v => (string?)v).ToList();
        Assert.Contains("2026-07-28", supported);
        Assert.NotNull(result["capabilities"]?["tools"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)result["instructions"]));

        Assert.Equal(0, await session.CloseAsync());
    }

    private static async Task InitializeAsync(RawStdioSession session)
    {
        await session.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "phase-08-stdio", ["version"] = "1" },
        });
        await session.NotifyAsync("notifications/initialized");
    }

    private static async Task<HashSet<string>> ListToolsAsync(RawStdioSession session)
    {
        var response = await session.RequestAsync("tools/list", new JsonObject());
        return Session.Result(response)["tools"]!.AsArray()
            .Select(tool => (string?)tool?["name"])
            .Where(name => name is not null)
            .Select(name => name!)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>JSON-RPC 响应里取 result；失败时把 stderr 尾部带进断言消息。</summary>
    private static class Session
    {
        internal static JsonObject Result(JsonObject response)
        {
            if (response["error"] is JsonObject error)
                throw new InvalidOperationException($"JSON-RPC 错误：{error.ToJsonString()}");
            return response["result"] as JsonObject ?? throw new InvalidOperationException($"响应缺少 result：{response.ToJsonString()}");
        }
    }

    /// <summary>按行读写的真实 stdio 会话；每个 stdout 行都必须能解析为 JSON-RPC 2.0 对象。</summary>
    private sealed class RawStdioSession : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly StreamWriter _stdin;
        private readonly StreamReader _stdout;
        private readonly StreamReader _stderr;
        private readonly StringBuilder _stdoutLog = new();
        private readonly ConcurrentQueue<string> _stderrLines = new();
        private readonly Task _stderrPump;
        private int _nextId;
        private bool _closed;

        private RawStdioSession(Process process)
        {
            _process = process;
            _stdin = process.StandardInput;
            _stdin.NewLine = "\n";
            _stdout = process.StandardOutput;
            _stderr = process.StandardError;
            // 常驻排空 stderr：产品 server 日志走 stderr，若只按需读取，管道写满后 server 会阻塞在日志上，
            // 表现为 stdout 永远等不到响应（真实挂死）。
            _stderrPump = PumpStderrAsync();
        }

        internal static RawStdioSession Start(IReadOnlyDictionary<string, string?>? environment = null)
        {
            var startInfo = StdioTestHost.ServerStart();
            if (environment is not null)
            {
                foreach (var (key, value) in environment)
                {
                    if (value is null) startInfo.Environment.Remove(key);
                    else startInfo.Environment[key] = value;
                }
            }
            return new RawStdioSession(Process.Start(startInfo)!);
        }

        internal async Task<JsonObject> RequestAsync(string method, JsonObject? parameters)
        {
            var id = ++_nextId;
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters is not null) message["params"] = parameters;
            await WriteAsync(message);

            while (true)
            {
                var line = await ReadLineAsync()
                    ?? throw new InvalidOperationException(
                        $"server 在响应前关闭 stdout（exitCode={(TryExitCode()?.ToString() ?? "running")}）\nstderr:\n{StderrTail()}");
                var response = JsonNode.Parse(line) as JsonObject
                    ?? throw new InvalidOperationException($"stdout 不是 JSON-RPC 对象：{line}\nstderr:\n{StderrTail()}");
                Assert.Equal("2.0", (string?)response["jsonrpc"]);
                if ((int?)response["id"] == id) return response;
                // 其他 id/通知不是本次响应：继续读（受测场景下不会出现并发请求）。
            }
        }

        internal async Task NotifyAsync(string method)
        {
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method });
        }

        /// <summary>关闭 stdin（EOF），等进程退出并继续校验剩余 stdout 行。</summary>
        internal async Task<int> CloseAsync()
        {
            if (!_closed)
            {
                _closed = true;
                _stdin.Close();
            }
            await _process.WaitForExitAsync(TestContext.Current.CancellationToken)
                .WaitAsync(ExitTimeout, TestContext.Current.CancellationToken);

            while (await ReadLineAsync() is { } line)
            {
                var message = JsonNode.Parse(line) as JsonObject
                    ?? throw new InvalidOperationException($"stdout 不是 JSON-RPC 对象：{line}");
                Assert.Equal("2.0", (string?)message["jsonrpc"]);
            }
            try { await _stderrPump.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); } catch { }
            return _process.ExitCode;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_closed && !_process.HasExited)
                {
                    _stdin.Close();
                    await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
            }
            catch
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            finally
            {
                try { await _stderrPump.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); } catch { }
                _stdin.Dispose();
                _stdout.Dispose();
                _stderr.Dispose();
                _process.Dispose();
            }
        }

        private async Task WriteAsync(JsonObject message)
        {
            var text = message.ToJsonString();
            await _stdin.WriteLineAsync(text.AsMemory(), TestContext.Current.CancellationToken);
            await _stdin.FlushAsync(TestContext.Current.CancellationToken);
        }

        private async Task<string?> ReadLineAsync()
        {
            var line = await _stdout.ReadLineAsync(TestContext.Current.CancellationToken);
            if (line is not null) _stdoutLog.AppendLine(line);
            return line;
        }

        private async Task PumpStderrAsync()
        {
            try
            {
                while (await _stderr.ReadLineAsync(CancellationToken.None) is { } line)
                    _stderrLines.Enqueue(line);
            }
            catch
            {
                // 进程退出或流被释放：排空结束。
            }
        }

        private string StderrTail(int lines = 50)
            => string.Join("\n", _stderrLines.TakeLast(lines));

        private int? TryExitCode()
        {
            try { return _process.HasExited ? _process.ExitCode : null; } catch { return null; }
        }
    }
}
