# DotNetDebugger.Session 开发指南

动态调试的**会话/状态层**（`DotNetDebugger.Session`）：在 Engine `DebugSession` 之上叠加单活动会话管理、停点事件缓冲快照、agent 轨迹环形日志，是宿主 `debug_*` MCP 工具的**共享会话中枢**。

## 边界纪律

- net10.0-windows10.0.22621.0，ProjectReference 仅 **Engine + Decompiler**（Decompiler 用于源码行断点解析）。无第三方包、无宿主反向依赖。
- 本层是「会话语义」而非「引擎细节」：不直接碰 ICorDebug/ClrDebug，一切经 Engine `DebugSession`。Engine 的模型类型（`DebugSessionState` 等）会被宿主工具直接引用作输出格式来源——改 Engine 枚举时留意宿主 `Tools/Debugger/`。命令取消、释放、断开与写值的失败语义约束见 `docs/architecture-current.md`「调试执行与生命周期」。
- 宿主持有**唯一的** `DebugSessionManager` 单例：包装在 `DotNetDebuggerMcp.Services.DebugSessionService.Manager`。**勿在各处 new 独立 Manager**。

## 结构（文件即职责，均在根命名空间 `DotNetDebugger.Session`）

- `DebugSessionManager.cs` — **v1 单活动会话管理器**：
  - `Active`（lock 读）/ `Actions`（agent 轨迹日志，跨会话累积）/ `GetInfo()` → `DebugSessionInfo`
  - `LaunchAndAttachAsync(commandLine, timeoutSeconds=30)`：**绕开 Engine launch 路径**（dbgshim CreateProcessForLaunch 不支持输出重定向，会污染 MCP stdio）——`SuspendedProcessLaunch` 以 CREATE_SUSPENDED + 匿名管道（句柄列表只继承三根标准句柄）自起进程，挂起期间 `RegisterForRuntimeStartup`；回调进入后阻塞门控（dbgshim 在回调返回前不放行运行时），门内 `AttachAsync` 并登记入口断点，放行后运行到 Main 入口停住（`InitialEntryStopSerial` 标记该内部停点）。目标**无需自带启动延迟**，短目标首次执行不再依赖附加速度。Engine launch 停在初始同步点但模块未加载——这是 `debug_launch` 与 `-dbg` 都走 attach 路径的原因。详见 `.review/phase-08-r1-architecture-finalization/CLR_STARTUP_RELIABILITY.md`。
  - `Activate` 替换旧会话不阻塞调用方：旧会话在后台断开并释放，换会话即自动回收旧会话。
- `SessionEventBuffer.cs` — 后台任务消费 `DebugSession.Events`，折叠成**最新状态快照** `CurrentState` + `LastStop`（`StopContext`），线程安全。**设计目的：让 debug_wait/debug_frame 等查询「不等停点、立即返回」**。只有停点类事件（状态变更/断点命中/单步完成/异常命中）更新状态与 `LastStop`；异常跳过、trace、条件失败与断点快照只更新各自的计数/轨迹/快照，不改变停点判断。
- `Evaluation/` — **表达式读值子集**：`ExpressionParser`（自研递归下降，不引 Roslyn——文法=规格，能解析即已支持；段数上限 `PathSegment.MaxSegments`）+ `ExpressionEvaluator`（`EvaluateCore` 同步核：字面量/`!`/比较逻辑单一来源，PathNode 经注入的 resolver 取值——**含路径的表达式经 Engine 的一次投泵入口整条求值、在同一停点快照内读完**，纯字面量不投泵；数值统一 decimal、字符串 Ordinal、布尔与 null 仅 ==/!=）+ `ExpressionConditionEvaluator`（**条件断点求值器**：实现 Engine 定义的 `IBreakpointConditionEvaluator` 依赖倒置契约，建会话时注入单例；红线=泵线程内纯计算+pathResolver 直读，绝不触碰 session/命令泵——再入死锁）。`ExpressionEvaluationException.Message` 即面向 agent 的中文提示（宿主直接展示）。
- `AgentActionLog.cs` — agent 轨迹环形日志（MaxEntries=1000，超限逐最旧），`Log`/`Snapshot`/`Clear`；`DebugTimeline` 的「动作」数据源。**数据由宿主工具层喂**（每个 `debug_*` 工具成功/失败都写一条）。
- `Models/SessionModels.cs` — `StopContext`（断点=「breakpoint {id}」、step=step reason、异常=异常类型；`StopSerial` 与引擎停点事件同值，写值等有副作用操作据此把请求绑定到该停点）+ `DebugSessionInfo`。

## 验证（tests/DotNetDebugger.Session.Tests）

```bash
dotnet test --project tests/DotNetDebugger.Session.Tests/DotNetDebugger.Session.Tests.csproj
```

- 同样真实 attach DebugTarget 子进程（TestTarget 包装，排空 stdout/stderr），**必须串行**（`AssemblyInfo.cs` 已 `Parallelization(ParallelMode.None)`，ICorDebug 会话相互干扰）。DebugTarget 由 `tests/Fixtures/generate-testdata.ps1` 生成且 git 忽略——先跑脚本再测。
- `AgentActionLogTests` 纯内存无进程，可快速跑；其余含真实会话。
- 改 `LaunchAndAttachAsync` 的 CLR 启动蹲守/attach 逻辑会影响宿主 `debug_launch` 端到端（`DebugMcpToolsTests`）——同步验证。
