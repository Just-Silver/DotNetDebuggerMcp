# tests 测试套件导航

仓库测试按被测项目拆分（`slnx` `/tests/` 下 6 个项目，xunit.v3 4.0.0 + Microsoft.NET.Test.Sdk，global.json 配置 MTP 运行器）。各测试项目细节见对应 `src/*/AGENTS.md` 的「验证」节；此处只记跨套件共享要点。

## 项目映射

| 测试项目 | 被测 | 关键点 |
|---|---|---|
| `DotNetDebugger.Decompiler.Tests` | Decompiler 库 | DocumentService 三套（语句级映射）+ 反编译后文件句柄释放回归（`AssemblyFileHandleTests`）+ 经库 internals；其余组件单测在宿主测试项目 |
| `DotNetDebugger.Engine.Tests` | Engine | 真实 attach DebugTarget 子进程；**必须串行**（AssemblyInfo.cs ParallelMode.None） |
| `SharpSight.Agent.Core.Tests` | SharpSight.Agent.Core 库 | 发现文件/命名管道/协议/诊断 |
| `SharpSight.Agent.Wpf.Tests` | SharpSight.Agent.Wpf | WPF .NET 8/10 夹具的运行时对象 IPC 验收，CI 在 `ui-agent` 作业内独立运行 |
| `DotNetDebugger.Session.Tests` | Session | 真实 attach；**必须串行**；AgentActionLogTests 纯内存可快跑 |
| `DotNetDebuggerMcp.Tests` | 宿主 | 最全：缓存/管道/校验/工具/更新检查 + debug 工具端到端 + 会话级并发回归 |

## 共享纪律

- 自动接入阶段验收：`pwsh -File tests/Fixtures/generate-startup-hook-testdata.ps1 -ArtifactsPath <独立夹具目录>`，将 `SHARPSIGHT_TEST_STARTUP_FIXTURES` 设为这个绝对路径后运行 `StartupHookIntegrationTests`、`SingleFileRuntimeConfigTests`；无夹具环境的跳过不计通过。
- 绑定及对象诊断验收用 `pwsh -File tests/Fixtures/build-binding-diagnostic-fixtures.ps1 -ArtifactsPath <独立夹具目录>`，将 `SHARPSIGHT_BINDING_FIXTURES` 指向该绝对路径后运行 WPF 与 Avalonia 的 `BindingDiagnosticTests`、`BindingErrorsTests` 和 `RuntimeObjectTests`。CI 的 `ui-agent` 分片执行相同准备。
- 真实桌面测试必须使测试应用不主动激活前台；探针用 `WinExe` 或 `CreateNoWindow` 与输出重定向，不能以只隐藏 GUI 窗口代替禁止测试控制台。桌面观察只读取状态，不模拟系统输入。

- **目录职责分离**：`tests/Fixtures/` 放生成脚本与各夹具源码（如 `generate-testdata.ps1`、`WpfBindingSample/`、`AvaloniaSample/`，**受版本控制**）；`tests/TestData/` 是脚本产物目录，**整体 git 忽略**（`.gitignore` 一条 `tests/TestData/`）——新增夹具只需把源码放进 `Fixtures/`，产物自动落 `TestData/`，不用再改忽略规则。脚本产出 `DotNetDebuggerMcp.TestSamples.dll`（反编译/元数据用例）+ `DotNetDebuggerMcp.TestSamplesExt.dll`（跨程序集用例）+ `DebugTarget.exe/dll/runtimeconfig`（调试用例）+ `WpfBindingSample/`（WPF 绑定/命令/截图 + 运行时 Agent 用例，连同 `SharpSight.Agent.*.dll`）+ `AvaloniaSample/`（Avalonia 运行时 Agent 用例，整目录拷贝）。**新克隆/CI 必须先生成**：`powershell -ExecutionPolicy Bypass -File tests/Fixtures/generate-testdata.ps1`。
- 改 TestSamples/DebugTarget 源码后重跑生成脚本，并核对断点和成员定位断言使用本次编译产物的 token。只依赖业务行为的测试用例应从实际产物解析 token。
- 改 DebugTarget、CLR 启动或断点绑定时，执行[无参数冒烟与首次命中验证](../docs/development.md#工程与验证)。
- 各测试项目的 `TestDataPaths.cs`/`TestPaths.cs` 都从测试进程 CWD 上溯找 `DotNetDebuggerMcp.slnx` 再拼 dll 路径——路径解析基准是测试进程 CWD（`bin/Debug/net10.0-windows10.0.22621.0`）。
- 宿主测试里串行化使用 `AppServices` 静态状态的测试类（`CheckToolTests`/`ToolPipelineTests`/`CacheStatsToolTests`/各 ToolTests 等）标注 `[Collection("AppServices")]`——新增改静态单例注入的测试时加入同集合，避免并行竞态。
- **CI 测试分片**按 `.github/workflows/build.yml` 的五组过滤条件执行。`ui-agent`、`startup-hook` 按类选择，`debug-a` 按方法选择，`debug-b` 排除前一组方法，`core` 排除单独验证的类。视觉诊断矩阵另跑。修改过滤条件时，用 `dotnet test --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj -c Release --no-build --list-tests -- <分片过滤串>` 核对五组与单独验证的用例互斥且合计覆盖全量。`FrameworkPointTests`、`R2F08ClrQueueTests` 使用 `startup-hook` 夹具，`WheelEventContractTests` 使用 `ui-agent` 的 WheelSample 夹具。
- 真实调试/子进程套件（Engine.Tests、Session.Tests、宿主 `McpSessionConcurrencyTests`/`DebugMcpToolsTests`）相对慢，改相关代码时定向跑即可；全量测试前先 build + 生成 TestData。
