# DotNetDebuggerMcp 宿主开发指南

宿主 exe（`DotNetDebuggerMcp`，CLI 命令/NuGet 包 id 同名）：**唯一的 MCP 服务器 + CLI 入口**。无业务参数启动 MCP 服务器（stdio）；传 `-a`/`-c` 等进入命令行模式（复用与 MCP 工具相同的校验与执行逻辑）。全部 MCP 工具与执行管线在此层，反编译/元数据能力来自 Decompiler 库、调试能力来自 Engine/Session 库、UI 自动化与原生截图经 `SharpSight.Agent.Core` 与目标进程内 Agent（**Agent-only，无外部 UIA/物理输入回退**）。

> 本文件 + 各子项目 AGENTS.md（`src/*/AGENTS.md`）按项目拆分；根 `AGENTS.md` 是仓库级总览与共享约束。工具返回契约与输出格式的实现现状见 `docs/architecture-current.md`，目标形态见 `docs/architecture-target.md`。

## 目录结构（每目录一个命名空间）

- `Tools/`（`DotNetDebuggerMcp.Tools`）— 反编译 4（Decompile/DecompileMember/DecompileIl/DecompileToDir，后者含 `project=true` 项目模式）+ 元数据 12（ListTypes/Signature/Hierarchy/Dependencies/CallGraph/AssemblyInfo/InterfaceUsage/GenericInstantiation/SearchString/FieldAccess/CallChain/CacheStats）+ **`Debugger/`（`debug_*` 工具类 + `UiTools` UI 自动化）** + **`Screenshot/`（Agent 原生截图工具，见下）**
- `Tools/Debugger/` — **动态调试 MCP 工具面**：
  - `DebugSessionTool`：`debug_launch`/`debug_attach`/`debug_session`（action=disconnect/terminate/reset）/`debug_wait`（waitSeconds=0 即时状态，>0 等停）
  - `DebugBreakpointTool`：`debug_breakpoint`（action=set/list/remove/clear；set 支持 token / typeName+memberName / typeName+line / sourcePath+line，模块未加载=登记待绑定）
  - `DebugControlTool`：`debug_continue`/`debug_step`(kind=into/over/out)/`debug_wait`（超时返回当前状态不报错）
  - `DebugInspectTool`：`debug_frame`（一次给调用栈 + 当前帧变量）/`debug_threads`
  - `DebugExceptionTool`：`debug_exceptions`（action=set/clear 控制 first-chance 停点过滤，typeName 空=全部；action=observe/unobserve/status 控制并查询有界异常阶段记录）
  - `RuntimeHistoryTool`：`runtime_history`（宿主进程内运行时证据历史的过滤查询与翻页；结构化返回，语义见 `docs/architecture-current.md`「运行时证据历史」）
  - 全部是 `Services.DebugSessionService.Manager` 的薄包装；控制类工具异步返回（带默认超时），**不等停点**（`debug_wait` 例外）；栈/变量读取前置校验停点状态；缺省 threadId=0 用最近停点线程。每个工具调用后写 `Manager.Actions.Log(...)`。
  - `UiTools`：`ui_instances`（运行时 Agent 实例发现）与 WPF/Avalonia 进程内 UI 工具。通过 `Services.AgentUi` 解析实例，操作优先使用 `ui_find` 返回的 `node`。基于序号的副作用操作必须带 `frameId`。`focus`、`windowstate` 等可能改变真实前台的操作需 `allowForegroundChange=true`。目标被 CLR 调试器暂停时返回限制。`OutcomeUnknown` 先查实际状态。
- `Tools/Screenshot/` — **Agent 原生截图工具面**（`DotNetDebuggerMcp.Tools.Screenshot`；独立于调试会话，不属 `debug_*`）：
  - `ScreenshotTool`：`screenshot`（**Agent-only**，不要求调试会话；只对已接入 `SharpSight.Agent.Wpf`/`.Avalonia` 的进程做原生窗口/元素截图，mode=auto/window/element；返回 `CallToolResult` 图片块双轨（内联 image 块 / 落盘只回路径、无 image 块）；不走 Manager/缓存/ToolPipeline、不写 Actions）。原生子表面可能空白，结果返回 `limitation`。
- `DebugCli/` — `DebugCliRunner`：`-dbg` 一次性调试（**与 MCP debug 工具完全独立**：自建 `DebugSessionManager`，经 `LaunchAndAttachAsync` + 事件缓冲完成「附加 → 设断点 → 继续 → 等命中 → 读帧 → 收尾」，不经过宿主单例 Manager/动作日志/运行时历史），供手动验证引擎。
- `Services/` — `DebugSessionService`（静态单例包装 Session `DebugSessionManager`）、`AgentUi`（运行时 Agent 实例解析/调用/节点快照/调试暂停检测）、`CheckTool`（非 MCP 工具，CLI `-c`）、`AppServices`（Cache/Pipeline/NuGet/Updater/StatusReport 单例）、`ToolExecutor`。**本层不得反向引用 Tools**。
- `Pipeline/ToolPipeline.cs` — 共享执行管道：缓存命中 → 进程内反编译回源（同 key 并发单飞）→ lines 分页；错误提示不入缓存。
- `Caching/DecompileCache.cs` — LRU + 滑动过期 + 定时清理；反编译与元数据共用。
- `Formatting/OutputFormatter.cs` + `SectionBuilder.cs` — 头部信息块、`#MEMBER` 行、`（无）` 占位、行号分页。
- `Pagination/PageSpec.cs` + `Pagination/CursorPage.cs` — 行页（1-based 闭区间 + 下一页推导）与按 ID 游标页（`limit+1` 探测）基元；结构化对象/绑定历史仍用各自分页。
- `Results/AgentFailure.cs` + `Formatting/AgentFailureText.cs` — 统一失败事实（结果种类/请求 Id/执行阶段）与其文本渲染。
- 改 `RuntimeHistory/` 时按[运行时证据历史](../../docs/architecture-current.md#运行时证据历史runtimehistory)核对实例隔离、索引和原件分页、续读及淘汰边界。用真实 stdio 验证结构化响应和握手。
- `Configuration/` — `AppConfig`、`AppText`（转发 Decompiler 库 `DecompilerText`）、`HandshakeText`（握手 `ServerInstructions` 的全量文本；服务端能力族开关已移除，无按族裁剪）、`CacheSignatures`（**改动必须同步 `CacheStatsTool.ToolNames`**）、`ToolParameterText`。**调试工具文案目前各工具内联、未集中**。
- `Validation/ArgumentValidators.cs` — 共享校验。**debug 工具校验目前内联**（`TryParseToken`/`RequireStopped` 等），未走共享校验器。
- `UpdateCheck/` — NuGet 更新检查（磁盘缓存，成功 TTL 24h/失败 1h）。

## 入口（DotNetDebuggerMcpCmd.cs）

- 业务参数：`-a` 反编译系 / `-l -nc -ns` list_types / `-s -hc -d -cg -iu -gi -cc -ai` 元数据系 / `-ss` search_literals / `-fa -fn` field_access / `-mn -tt` decompile_member / `-tk` token 定位 / `-o [-p]` 写盘 / `-ln` 分页 / `--timeout`(默认 30) / `-c` 更新检查 / **`-dbg <exe>` + `-dbg-bp <token>` + `-dbg-offset`** 一次性调试 / `-v` `-h`。分发逻辑在 `DispatchCliAsync`（与 MCP 工具同一执行逻辑）。
- MCP 启动分支：`ClearProviders` + `AddConsole(LogToStandardErrorThreshold = Trace)`（**stdout 只承载 MCP 协议帧，日志必须走 stderr**——配置细节与重验要求见 `docs/development.md`「工程与验证」，护栏 `McpStdioProtocolTests`/`McpSessionConcurrencyTests`）。工具经 SDK 原生 `WithToolsFromAssembly()` **统一注册**（无能力族开关/过滤），握手简介由 `HandshakeText.Build` 全量注入 `ServerInstructions`；宿主退出（stdin EOF/异常）在 `finally` 释放调试会话与缓存。

## 验证

```powershell
dotnet build -c Release src/DotNetDebuggerMcp/DotNetDebuggerMcp.csproj
dotnet test --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj    # 单测（含 debug 工具端到端 / 会话级并发回归）
dotnet run -c Release --project src/DotNetDebuggerMcp.Client/DotNetDebuggerMcp.Client.csproj   # 端到端（先单独 Release 构建 server 再启动 DLL，覆盖反编译/元数据工具面）
$server = './src/DotNetDebuggerMcp/bin/Release/net10.0-windows10.0.22621.0/DotNetDebuggerMcp.exe'
$work = & $server -a tests/TestData/DebugTarget.dll -s -t DebugTarget.Program | Select-String '\bWork\(int\)'
$method = [regex]::Match($work.Line, '0x[0-9A-Fa-f]{8}').Value
if (!$method) { throw '未取得 Work(int) 的方法标记' }
& $server -dbg tests/TestData/DebugTarget.exe -dbg-bp $method --timeout 20
```

- 测试需先 `generate-testdata.ps1` 生成 `tests/TestData/*.dll`（git 忽略，CI 已自动跑脚本）。
- 关键回归：`McpSessionConcurrencyTests`（stdout 零噪声护栏）、`DebugMcpToolsTests`（真实子进程 debug_launch→断点→continue→state→stack/variables→disconnect 闭环）、`CacheStatsToolTests`/`ToolPipelineTests` 等 AppServices collection 串行。
- 本地调试热重载步骤见根 `AGENTS.md`「命令」节。
