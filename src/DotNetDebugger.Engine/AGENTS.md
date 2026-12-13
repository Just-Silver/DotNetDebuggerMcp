# DotNetDebugger.Engine 开发指南

进程内 .NET 动态调试**引擎**（`DotNetDebugger.Engine`，v1）：ICorDebug 通道（ClrDebug + dbgshim），支持启动/附加目标进程、按 模块名+方法 token+IL offset 下断点、continue、单步、读线程/调用栈/局部变量与对象结构、first-chance 异常断点与有界异常阶段观察，统一对外暴露 `DebugEvent` 事件流。

## 边界纪律

- net10.0-windows10.0.22621.0，**只引 NuGet**：`ClrDebug 0.4.2` + `Microsoft.Diagnostics.DbgShim.win-x64 10.0.731102`。无 ProjectReference、无 MCP/DI/日志/Decompiler 依赖。（本库不含截图能力。）
- **dbgshim 必引 RID 子包 `win-x64`**：主包 `Microsoft.Diagnostics.DbgShim` 是空壳内部元包（官方注明 not meant for direct consumption，勿直引）；子包只负责把 `runtimes/win-x64/native/dbgshim.dll` 带到输出目录，ClrDebug 的 `DbgShim` 类封装其调用。
- 引擎是纯能力层：**不反编译、不解析类型名**（栈帧/断点定位全用 token），供 Session 库 / 宿主在之上叠加。不得反向引用它们。

## 结构（命名空间即目录）

```
Engine/    DebugEngineCore / CorDebugBootstrap / DbgShimLoader /
           CallbackHandler / DebugCommandQueue / BreakpointManager /
           SymbolNameResolver / TypeNameResolver / ClrProcessFinder /
           ExceptionCaptureBudget / ExceptionEvidence /
           DebugCommandCanceledException / DebugPathWriteCommittedException / DebugPathWriteNotExecutedException(公开失败类型)
Session/   DebugSession / DebugBreakpoint / ExceptionBreakpointFilter /
           IBreakpointConditionEvaluator(条件断点求值契约，Session 库实现注入) /
           ISourceLineBreakpointResolver(源行断点解析契约，Session 库实现注入)
Stepping/  StepperManager
Models/    DebugEvent / DebugSessionState / DebugStackFrame / DebugThreadInfo /
           DebugValue / DebugVariable / FrameLocation / BreakpointSnapshot /
           PathSegment / DebugEvalResult / DebugWriteValue / ExceptionDebugConfig   （纯数据 record）
```

- `Session/DebugSession.cs` — **对外门面**（v1 单活动会话，命名空间 `DotNetDebugger.Engine.Session`）：静态工厂 `LaunchAsync(commandLine, timeoutMs)` / `AttachAsync(processId)`；`Events` 暴露 `IAsyncEnumerable<DebugEvent>`（无界 Channel，attach 后立刻订阅也能追到缓冲历史）；`SetBreakpointAsync(moduleName, token, ilOffset)` / `GetBreakpointsAsync` / `GetModulePathAsync(moduleName)`（模块短名→全路径，停点无条件跟随用）/ `ContinueAsync` / `StepInto/Over/OutAsync` / `GetThreads/StackFrames/VariablesAsync` / 异常断点 / `DisconnectAsync`。

## 线程模型（核心纪律，勿破坏）

- **全部 ICorDebug 调用在一条专用 MTA 后台线程**（"DebugEngineMTA"，`SetApartmentState(MTA)`——ClrDebug 硬性要求）。引导成功后同一线程转命令泵（`RunCommandPump`）。
- **回调线程只入队，绝不在回调线程调 Continue**（与命令并发会导致 `CORDBG_E_SUPERFLOUS_CONTINUE`/卡死）。事件由回调写入内部事件通道，再由泵线程派发。
- 命令泵单线程串行：事件处理与命令执行同线程，避免并发 Continue；空闲时短暂让出。**具体泵循环顺序、释放与断开命令序列属于实现细节**，改这些路径前先读当前实现，勿按旧顺序假设（约束见 `docs/architecture-current.md`「调试执行与生命周期」）。
- 对外命令经队列投递并等待完成（带取消与超时）。事件发布必须在「写入可回放 Channel」与「直接交给事件汇」之间二选一：一旦接入事件汇，事件不再同时写 Channel，避免无消费者时累积 payload。**事件 `SessionId` 由会话门面生成并注入 core**，不要在 core 内自造身份。
- **释放不碰调用线程**：调用线程不直接调 ICorDebug，仍附加时复用会话断开路径；排队中的命令必须在泵线程退出时显式失败（不许留在无人读取的队列里让等待方悬挂），主调方异步等待线程退出，禁止同步 `Thread.Join`。
- **取消只对未开始生效**：排队未开始的命令取消后不执行，抛 `DebugCommandCanceledException`；已出队开始的命令取消不再生效，调用方等真实结果/失败，绝不伪报「未执行」。该类失败与释放/断开约束见 `docs/architecture-current.md`「调试执行与生命周期」。
- `_stoppedThreadId`（volatile）记录最近停住线程，单步/读栈取它。

## 关键坑知识

- **Continue 语义**：ICorDebug stop-counter 每次回调 +1、每次 Continue -1、且每次 Continue 只派发一个排队回调，故必须**循环 Continue 直到 `IsRunning=true`**（上限 100 防死循环）；容忍 `CORDBG_E_SUPERFLOUS_CONTINUE`（微软拼写少一 U）。
- **断点匹配不能按 RuntimeBreakpoint 引用比较**：ClrDebug 每次事件都新建 wrapper 实例，命中事件是新 wrapper，须按「模块 + 函数 token + IL offset」内容匹配（`BreakpointManager.Match`/`MatchContent`；模块名文件名级忽略大小写）。
- **pending 断点（模块未加载）**：`Add` 遇未登记模块不再抛错，登记为未绑定断点（`IsBound=false`），`TrackModule`（LoadModule 事件 / attach 枚举）时自动 `Bind` 重绑并回传重绑数（CallbackHandler 据此补发 BreakpointsChanged）；重绑失败（token 无效/无 IL）保持未绑定不阻塞进程。全部调用在 MTA 单线程，无并发。模块已加载时 token 错/无 IL 仍同步抛错（agent 立即拿到原因）；`CreateBreakpoint` 后**必须 `Activate(true)` 才生效**。
- **停点变量名解析（`SymbolNameResolver`）**：参数名来自 DLL 元数据 Param 表（无需 PDB），局部名来自**模块旁 portable PDB** 的 LocalScopes（`mr.GetLocalScopes(MethodDefinitionHandle)`——注意 API 在 Reader 上而非 MethodDebugInformation 上，槽位属性名是 `Index` 不是 Slot）。测试目标需 `generate-testdata.ps1` 拷出 `DebugTarget.pdb` 才有名；按 (模块路径, token) 缓存，解析失败静默回退 slot 展示。
- **对象/数组展开（`ReadValue(value, expand)`）**：顶层变量 expand=true 展开一级 children——对象按模块元数据字段清单（静态字段跳过）+ `GetFieldValue(cls.Raw, mdFieldDef)` 取值；数组按 `GetElementAtPosition` 线性取前 `MaxChildren`(32) 条；children 内不再递归（天然防环），引用浅读仅解字符串内容。字段 token 需模块 DLL 元数据（`CorDebugClass.Token`/`Module.Name`）。
- **路径求值（命令泵内纯读）**：整个外部求值必须压进**一条**泵命令、在同一停点快照内完成——逐段投泵会被排在其间的 continue/单步插队改变停点帧。根名在 locals/arguments（与 `ReadVariablesForThread` 同源：元数据参数名 + PDB 局部名）按名匹配（精确→忽略大小写→slotN 回退）+ `$exception` 伪根；逐段字段（全基类链 `ExactType→Base` 枚举 + 属性约定降级 `X→_x→_X→<X>k__BackingField`）/索引（数组 `GetElementAtPosition` 任意下标、字符串取单字符）直读，段数上限 `PathSegment.MaxSegments`(8)。坑：① `thread.CurrentException` 无在抛异常时 ClrDebug 抛 `S_FALSE`（DebugException），必须 try/catch 兜住；② 取字段前定位对象须处理 null 引用/数组/字符串/标量并给出附段号的中文诊断；③ 测试锚点不能用 Main 入口——attach 发生在 Main 已执行后（同 BreakpointTests 锚 Work 的时序），用 bag 模式的 `WorkBag`/`WorkScores` 入口（参数自入口即存活）。
- **单步坑（已修，勿回退）**：线程级裸 `thread.CreateStepper().Step()` 会**立即完成且 IP 不动**（StepCompleted 原地 +0x0，表象是「单步无效果」）——必须**帧级 `ilf.CreateStepper()`** + `SetInterceptMask(INTERCEPT_ALL & ~(SECURITY|CLASS_INIT))` + `SetUnmappedStopMask(STOP_NONE)` + **`StepRange`（当前语句 IL 区间 [序列点, 下一序列点)，`SymbolNameResolver.GetStatementIlRange`，PDB 提供）**。**无 PDB 回退也不能用裸 Step**（无序列点同样原地完成）——用 `StepRange([ip, ip+1))` 单条 IL 指令步进（dnSpy 无符号时同款）。循环回边停回循环头 offset 变小是合法的（`StepTests` 断言：首步离开入口、后续不原地）。Engine 测试套件在有/无 `DebugTarget.pdb` 两种状态下都应全绿（局部名断言仅在 PDB 在位时生效）。
- **launch 时序**：Engine launch 停在初始同步点但目标模块未必加载、直接 `LaunchAsync` 下断点会登记为 pending（重绑机制已实现）——Session 库的 `LaunchAndAttachAsync` 与宿主 `-dbg`/`debug_launch` 走「自起进程 + RegisterForRuntimeStartup 蹲守 CLR 启动（Main 前）再 Attach」路径（dbgshim 原生 launch 无法重定向输出故弃用），不直接用 Engine `LaunchAsync`。新代码留意这个分工。
- `StepperManager`（Stepping/）是**静态薄封装**（线程级裸 stepper）。真正生效的单步路径不经它——改单步逻辑前先确认实际执行路径（见上文「单步坑」）。
- **attach 窗口竞速（CI 实录，本地快机器踩不到）**：attach 完成与入口模块加载完成赛跑——`SyncLoadedModules` 快照若跑在加载完成之前，该模块既不在登记表也**不会再发 LoadModule 回调**（已加载完的模块无事件），登记表永久缺模块：pending 断点永不绑定、行断点解析报「已扫描：System.Private.CoreLib.dll」。自愈：`ContinueAsync` 在放行前检查未绑定断点，有则重扫（进程仍冻结=完备快照，能赶上 Main 入口类断点）并发布 BreakpointsChanged。
- **断开时目标已退出不算失败**：毫秒级目标在 `Continue` 后立刻退出、而 `ExitProcess` 回调尚未派发时，`Stop`/`Detach` 会返回「进程已终止/未同步」类 HRESULT。必须用 ICorDebug 确证或目标进程存活证据区分「已退出、无可断开对象」与真失败；真失败如实抛出、不吞。回归 `DisconnectExitRaceTests`。
- **写值与取消的失败边界**：写前校验/类型/转换失败（未写入）、写已执行但回读失败（已写入）、排队未开始被取消（未执行）、采集停点之后已离开该停点（未执行，`DebugPathWriteNotExecutedException`）必须是可区分的失败，宿主据此决定是否重试。类型与分层见 `docs/architecture-current.md`「调试执行与生命周期」。
- **停态 detach 守卫（勿回退成裸 detach 或紧接 Stop）**：`CordbProcess::Detach` 要求 synchronized，但**停态裸 detach** 与**停态恢复后紧接 Stop/Detach** 都会 fail-fast 打死目标（后者本轮实测稳定复现）。正确做法是 detach 命令只判定「是否仍停在引擎已发布的停点」（`_atPublishedStop`）：是则拒绝并交由完整断开序（清过滤/断点 → Continue → Stop → Detach）重试；「`TryIsRunning` 报未运行」不等于停点（Continue 后的未同步窗口同样报未运行，误判会让快速 attach/detach 间歇失败）。
- **写值必须绑定停点身份（勿退化为仅宿主检查）**：引擎停点序号随进出停点递增并随停点事件下发给会话快照；`SetPathValueAsync` 的可选 `expectedStopSerial` 在泵内比对，不一致即拒绝。宿主 `debug_set` 必须传采集时读到的序号——宿主侧「仍在停点」只是投递前快照，拦不住「写命令排在 continue 之后执行、落到新停点同名变量」。
- **条件断点**：条件先于命中计数求值——条件为假或求值失败时放行且不计命中，只有求值失败才发失败事件供 Session 计数反馈（真性 false 每轮都发会成噪声，故不发；否则「条件写错永不命中」会静默空等）。求值器由 Session 经依赖倒置注入，缺省不支持条件；求值发生在命令泵线程内、进程停住态，实现方只能是纯计算 + 路径直读，不得再入命令泵/会话。
- **异常停点只判定 first-chance**：过滤器为 null 时不暂停异常（v1 默认）；非 null 时命中才停，命中按类型全名相等或「.过滤名」后缀匹配（忽略大小写），不命中放行并发布 `ExceptionSkipped` 供 `debug_wait` 反馈。观察捕获与停点判定互相独立。

## 验证（tests/DotNetDebugger.Engine.Tests）

```bash
powershell -ExecutionPolicy Bypass -File tests/Fixtures/generate-testdata.ps1   # 先决：生成 DebugTarget.exe/dll（git 忽略）
dotnet test --project tests/DotNetDebugger.Engine.Tests/DotNetDebugger.Engine.Tests.csproj
```

- **真实 attach 子进程**（DebugTarget.exe，自带 delay 参数提供 attach 窗口），非 mock。**必须串行**：`AssemblyInfo.cs` 已 `[assembly: Xunit.v3.Parallelization(ParallelMode.None)]`——并行 attach 多个目标会使 ICorDebug/dbgshim 会话相互干扰（实测集体超时）。勿删该特性。
- 覆盖：attach→退出事件流、断点（token 用 BCL System.Reflection.Metadata 读 DebugTarget.dll，Engine 测试不引 Decompiler）、单步 ×3、栈/线程/变量读取、first-chance 异常断点（throw 模式）、**关闭/释放回归（`EngineShutdownTests`：停点释放后目标继续运行且可再次附加；释放期间排队命令必然执行或显式失败，不悬挂）**、**停点求值原子性（`EvaluateOnPumpTests`）**、**写值失败边界（`WriteCommittedExceptionTests`：排队取消不写入、写后回读失败报已写入；`WriteStopIdentityTests`：并发 continue 后旧停点写被拒且新停点同名变量未污染；`CommandRegistrationLeakTests`：迟到取消注册仍被释放、不重复释放）**、**停态 detach 守卫（`DisconnectStoppedGuardTests`：停态拒绝裸 detach，由完整断开序重试）**、**目标退出竞态（`DisconnectExitRaceTests`：继续后立刻断开，连续 25 轮不误报）**。每测试含真实进程 attach + 秒级 delay，**相对慢，不宜频繁全量跑**。
- 测试自身起目标进程必须**排空 stdout/stderr**（`DebugTargetProcess.cs` 已做，否则子进程写满管道会卡死——与宿主日志纪律同源教训）。
- 改 DebugTarget 需重跑脚本；token 随源码变化，测试断言会漂移——不 rename/remove 既有类型。
