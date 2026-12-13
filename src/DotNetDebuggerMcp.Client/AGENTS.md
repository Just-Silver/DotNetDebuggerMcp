# DotNetDebuggerMcp.Client 开发指南

端到端验证客户端：先单独 Release 构建 server，再以 `dotnet <dll>` 启动并建立 stdio 连接；对全部**反编译/元数据工具**做全参数场景验证，并覆盖 4 个 `ui_*` 参数校验拒绝路径（**不含 `debug_*` 调试工具与 `cache_stats`**）。是「改工具后本机手动验收」的主要手段（CI 不跑端到端）。非单测，不进 slnx 测试套件（独立 Exe，唯一包依赖 ModelContextProtocol 2.4.1）。

## 结构

- `*Cases.cs`（16 个）— 每工具一个场景集，覆盖全参数 + 错误场景：
  Decompile / DecompileMember / DecompileIl / ListTypes / DecompileToDir(+ToProject) / Signature / Hierarchy / Dependencies / CallGraph / AssemblyInfo / InterfaceUsage / GenericInstantiation / CallChain（含跨程序集 `ExtDll` 入口）/ SearchString / FieldAccess / VisualDiagnostic（`ui_*` 拒绝路径）。
  **新增工具时新建对应 Cases 文件**（或并入既有文件），各工具全参数补一条用例。
- `ToolCallCase.cs` — 场景记录：`Tool`/`Label`/`Args`/`ExpectedContains`（结果必含子串，null 不查）/`MustNotContain`/`ExpectSuccess`。预期「返回中文错误提示」的场景设 `ExpectSuccess=false`（失败可由中文提示文本或 `IsError` 表达，两者都没有才 FAIL）。
- `ClientRunner.cs` — 执行器：`ConnectAsync` 先 `dotnet build -c Release`，再由 `msbuild -getProperty:TargetPath` 解析产物并以 `dotnet <dll>` 启动 server（构建日志由本进程接走，不进入 stdio）；实现 `IAsyncDisposable` 异步释放 MCP 客户端。`ListToolsAsync` 断言工具数 ≥13 且含关键名；`CallAsync` 提取文本块跑断言、打印前 200 字符与 PASS/FAIL，累计 `Failures`。
- `TestDataHelper.cs` — 共享测试标识：上溯找 `DotNetDebuggerMcp.slnx` 定 `RepoRoot`；**显式指 `DotNetDebuggerMcp.TestSamples.dll`（`Dll`）——不能按「第一个 dll」取，字母序会选错 TestSamplesExt**；类型/成员标识集中在常量（BigClass/Class0001/…）。改测试数据时同步维护。
- `Program.cs` — 入口：组路径 → 跑 `ListToolsAsync` + 全部 Cases → 断言写盘产物（`tests/.dotnetdebugger-client-out/` 下 `.cs` 文件数 >0）→ **文件句柄释放断言**（Ext 反编译后紧随 `LockProbe`：server 进程仍存活时独占打开 Ext/主样本 dll——残留依赖句柄回归会锁住构建输出目录，用户侧 `dotnet build` 报 MSB3061/MSB3021）→ `finally` 清理该目录；失败数 >0 时 `Environment.ExitCode = 1`。

## 运行与纪律

```bash
dotnet run -c Release --project src/DotNetDebuggerMcp.Client/DotNetDebuggerMcp.Client.csproj
```

- 前置：`tests/TestData/*.dll` 需存在（`generate-testdata.ps1` 生成、git 忽略）。
- 端到端先单独构建 **Release** server 再启动其 DLL；产物目录 `tests/.dotnetdebugger-client-out/` 已在 .gitignore 且 Program finally 必清，`await using` 释放客户端连接。
- 改 server 代码 → 验证流程：build 通过 → 单元测试通过 → 跑本 Client 全绿（含工具列表断言 + 每工具全参数覆盖 + 错误场景文本断言 + 写盘产物断言）为验收依据。
- 工具的返回文本/提示会随反编译文案调整而变——**改文案（`AppText`/DecompilerText）后同步核对各 Cases 的 `ExpectedContains`**，否则端到端假红/假绿。
