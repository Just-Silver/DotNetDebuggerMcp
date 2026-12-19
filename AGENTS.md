# AGENTS.md

基于 [ICSharpCode.Decompiler](https://github.com/icsharpcode/ilspy) + [ClrDebug/ICorDebug](https://github.com/tylerjensen/ClrDebug) 的 **.NET MCP 服务器**（NuGet 包 id / CLI 命令 `DotNetDebuggerMcp`）：对 .NET 程序集（dll/exe）做反编译、类型/成员/调用关系静态分析，并对 .NET 进程做**动态调试**（launch/attach、断点、单步、读栈/变量）。反编译与调试引擎均内置，随 NuGet 包分发。

## 项目地图（指令文件按项目拆分，先进对的门）

每个项目目录下有专属 `AGENTS.md`，含该项目的结构/边界/踩坑/验证——**改哪个项目先读哪个**：

| 路径 | 项目 | 进门前读 |
|---|---|---|
| `src/DotNetDebugger.Decompiler/` | 反编译/静态分析能力库 | `src/DotNetDebugger.Decompiler/AGENTS.md` |
| `src/DotNetDebugger.Engine/` | 动态调试引擎（ICorDebug） | `src/DotNetDebugger.Engine/AGENTS.md` |
| `src/SharpSight.Agent.Core/` | 运行时 Agent 共享层（发现文件、命名管道、协议、客户端） | `src/SharpSight.Agent.Core/AGENTS.md` |
| `src/SharpSight.Agent.Wpf/` | WPF 进程内 Agent（视觉树/绑定/命令/路由事件/原生截图） | `src/SharpSight.Agent.Wpf/AGENTS.md` |
| `src/SharpSight.Agent.Avalonia/` | Avalonia 进程内 Agent | `src/SharpSight.Agent.Avalonia/AGENTS.md` |
| `src/SharpSight.Agent.StartupHook/` | 随宿主分发的内部自动接入入口 | `src/SharpSight.Agent.StartupHook/AGENTS.md` |
| `src/DotNetDebugger.Session/` | 会话/状态层（宿主共享中枢） | `src/DotNetDebugger.Session/AGENTS.md` |
| `src/DotNetDebuggerMcp/` | **宿主 exe**（MCP+CLI） | `src/DotNetDebuggerMcp/AGENTS.md` |
| `src/DotNetDebuggerMcp.Client/` | 端到端验证客户端 | `src/DotNetDebuggerMcp.Client/AGENTS.md` |
| `tests/` | 6 个测试项目 + `Fixtures/`（夹具源码与生成脚本）+ `TestData/`（产物，整体忽略） | `tests/AGENTS.md` |

## 文档总入口

[`docs/README.md`](docs/README.md) — docs 树「文档 → 负责 / 不写」唯一索引，新增文档必须登记；开发规范、架构、路线与开放事项均从该索引进入。近期待办见各项目目录 `TODO.md`（项目工作入口）。

## 开发铁律

> **原则：遇事不猜，先查后改。**

- 不熟悉 API/模块实现/报错原因时，**严禁凭经验臆测或盲目修改**。查证顺序见 `docs/development.md`「参考源码研究」（`../ReferenceSources/`，先核对路径/版本/提交/许可证，源码只读，不入产品构建）。
- 禁止：凭感觉试错、复制粘贴未经验证的代码、忽略官方/社区最佳实践。

## Git 里程碑（强制）

- 开发前核对当前分支、HEAD commit 和 tree、暂存区、未暂存及未跟踪文件，区分用户修改与任务范围。
- 关键缺陷修复、模块开发及架构里程碑完成并验证后分别实际提交，不等大型阶段结束才合并为一次提交，也不机械规定数量。每次仅纳入逻辑相关的源码、测试与必要文档，用中文准确说明目的。
- 最终交付前核对提交历史、HEAD tree 与交付源码。本阶段产品修改必须全部正式提交，不遗留未提交内容。
- 禁止提交构建产物、缓存、审查包、参考源码和凭证。不得擅自执行 `reset --hard`、`rebase`、`amend`、`squash` 或覆盖用户修改。开发和审查交付期间不执行远程 push，不推送发布 tag。

## 关键约束（跨项目共享）

- **全项目异步优先**。I/O、IPC、进程通信和长请求使用适用的原生异步 API，逐层传播取消。纯内存计算和必须同步的框架 API 可以同步执行。禁止无故阻塞等待异步任务，禁止用 `Task.Run` 包装同步 I/O 来充当异步，也不得在 UI Dispatcher 上长时间阻塞。详见[工程与验证](docs/development.md#工程与验证)。
- **四包独立发版**。宿主、Core、WPF、Avalonia 分别判断变更和版本。只给有实际发布内容的包升版、打包和上传，未变更包复用 NuGet 正式原件。禁止为统一版本或提交号而连带升版。发版前按 [工程与验证](docs/development.md#工程与验证) 核对来源、依赖和宿主载荷。
- **通过 Phase 10 发布门槛且取得用户明确授权后才可推 `v*` 标签**。标签触发 CI 发布到 NuGet 与 GitHub Release，正文取 CHANGELOG 对应版本段。
- **改 MCP 工具（新增/删除/改名/加参/改默认值/改行为）必须同步工具 `[Description]` 与服务器握手简介，与代码改动同 commit**——二者是 agent 的「可见」与「触发」通道，漏改等于新能力不可被发现。护栏：`DotNetDebuggerMcpCmdTests.握手_*` 系列断言。
- 工程惯例：修改逻辑后 build 通过 + 单元测试通过 + 本机跑 Client/CLI 确认输出（CI 的 build.yml 只做 build/test/发布，不跑端到端）。

## 命令

```bash
dotnet build -c Release src/DotNetDebuggerMcp/DotNetDebuggerMcp.csproj
dotnet test --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj          # 宿主全量单测
dotnet run -c Release --project src/DotNetDebuggerMcp.Client/DotNetDebuggerMcp.Client.csproj   # 端到端验证（先单独 Release 构建 server，再启动其 DLL）
powershell -ExecutionPolicy Bypass -File tests/Fixtures/generate-testdata.ps1               # 重新生成测试程序集（git 忽略，新克隆/CI 前置）
```

- **先跑 `generate-testdata.ps1` 再跑测试**：`tests/Fixtures/` 放脚本与夹具源码（受版本控制），`tests/TestData/` 是产物目录、整体 git 忽略。
- CLI 调试（行为与 MCP 工具一致）：`-a <dll> -t <TypeName>` / `-mn` / `-s` / `-hc` / `-d` / `-cg` / `-iu -gi -ss -fa` / `-cc` / `-l c` / `-o [-p]` / `-c` / **`-dbg <exe> -dbg-bp <token>`**；通用 `-ln start-end` 分页、`--timeout`。完整参数表见 `DotNetDebuggerMcpCmd.cs` 与 README。
- 本地调试注意：根 `opencode.json` 把本仓库 MCP server 绑定到 `src/DotNetDebuggerMcp/bin/Debug/net10.0-windows10.0.22621.0/DotNetDebuggerMcp.exe`。改完 server 代码后，改动 `opencode.json` 任意有效字段再改回即触发动态重载，无需重启 opencode；该进程会锁定输出目录（再构建报 MSB3021），需边改边验时先 Release 构建、临时指向 Release 输出。
- 单测里 `ToolPipeline` 的 assembly 路径解析基准是测试进程 CWD；访问 `tests/TestData` 用各测试项目 `TestDataPaths`/`TestPaths`（上溯找 `DotNetDebuggerMcp.slnx`）。
