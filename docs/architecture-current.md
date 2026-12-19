<!-- 职责：记录当前实现与现行技术约束；不写：目标规范、阶段顺序与验收统计。 -->
# 当前架构

本文只记录**工作区当前源码可证的事实**，供后续实施与审查对照，**不得当作目标规范引用**：目标形态见[目标架构](architecture-target.md)，阶段顺序见[开发路线](ROADMAP.md)，全局产品与副作用边界见[全局开发规范](development.md)。Phase 08 的公共模块与暴露层变更按当前代码记录；尚无实测证据的验收结论统一登记在[开放问题](planning/open-questions.md)，本页不据此宣称已通过验收。

Phase 03 从路线重整冻结树 `4c638d0eae89d9a8a0c57722432eb9c268f848e8` 起步；Phase 04 在其上增加运行时框架日志、CLR 异常阶段观察与 UI 条件等待。当前调用语义与可观察边界见[UI 深度诊断](runtime-ui-diagnostics.md)、[运行时绑定诊断](runtime-binding-diagnostics.md)、[运行时框架日志](runtime-logs.md)和[运行时对象诊断](runtime-object-diagnostics.md)。

## 项目与依赖层次

| 项目 | 角色 | 依赖 |
|---|---|---|
| `src/DotNetDebugger.Decompiler` | 反编译/元数据能力库 | 仅 ICSharpCode.Decompiler |
| `src/DotNetDebugger.Engine` | 动态调试引擎（ICorDebug） | 仅 ClrDebug + DbgShim.win-x64 |
| `src/DotNetDebugger.Session` | 调试会话/状态层 | Engine + Decompiler |
| `src/SharpSight.Agent.Core` | 运行时 Agent 共享层：协议、管道服务端/客户端、发现、诊断模型 | 零宿主、零 UI 框架依赖 |
| `src/SharpSight.Agent.Wpf` / `.Avalonia` | 框架适配与进程内 Agent | Core + 对应框架包 |
| `src/SharpSight.Agent.StartupHook` | 自动接入入口（探测框架并加载 Agent） | Core，`IsPackable=false` 不独立发包 |
| `src/DotNetDebuggerMcp` | **唯一 MCP 服务器 + CLI 宿主** | Decompiler + Engine + Session + Agent.Core |
| `src/DotNetDebuggerMcp.Client` | 端到端验证客户端 | 测试用途，不发布 |

依赖从宿主指向会话与能力库。能力库不反向引用宿主。[目标架构](architecture-target.md#领域与公共机制)

## 公共技术模块（Phase 08）

| 模块 | 当前实现 |
|---|---|
| Caching | `DecompileCache` 为进程级 LRU，30 分钟滑动过期、5 分钟定时清理。64 MiB 按 `OutputFormatter.CountBytes` 的文本估算口径计量（每行字符数加一，未计托管堆开销）。单条超出预算时仍可分页读取，不写入缓存，也不驱逐无关查询。键包含归一化路径、文件指纹及参数签名。`FileFingerprint` 在同一句柄读取写入、变更、创建时间及长度，写回前复核，`DebugDocumentCache` 复用同一口径。NTFS 上保留写入时间的替换仍可由变更时间识别。文件系统若未更新这些字段，等长内容变更仍可能无法辨别。 |
| Pagination | `PageSpec` 表示 1-based 闭区间行页，直接切领域实体并提供下一页推导；`CursorPage` 为按 ID 排序的游标页提供 `limit + 1` 探测与 `NextAfterId`。对象读取、绑定错误历史仍使用各自已有的结构化分页/游标。 |
| Formatting | `OutputFormatter`/`SectionBuilder` 统一头部信息块、`#MEMBER` 分隔行、占位与行号分页；`AgentFailureText` 把 `Results.AgentFailure` 渲染为可读文本。多数工具仍返回文本，`runtime_history` 使用结构化返回，`screenshot` 返回 `CallToolResult`；表达形式按工具契约选择，无全局格式切换参数。 |
| RuntimeHistory | 宿主进程内、只追加的不可变证据历史，查询入口 `runtime_history`，详见下节。 |
| Results | `AgentFailure` 统一携带 `AgentOutcome`、`RequestId` 与 `AgentCallStage`，供错误文本区分未执行、结果未知等状态；协议错误、领域结果与已核验业务结果仍由调用点分别表达，尚无全局统一返回包装。 |

## 运行时证据历史（RuntimeHistory）

- **生命周期**：历史由 MCP 宿主在进程内有界持有，记录不可变、只追加，宿主退出即释放；无清空工具、无持久化、无后台主动采集或为历史额外读取应用状态。
- **资源边界**　宿主最多保留 4096 条索引、64 MiB 序列化原件。单条原件超过 2 MiB 或序列化失败时仍保留索引，`evidenceRetained=false`，`evidenceUnavailableReason` 分别为 `PayloadLimit` 或 `SerializationFailed`。总量或条数超限时按写入顺序淘汰。索引和托管对象开销另计。
- **查询与翻页**　按实例、应用、PID、`kind`、`subject` 和时间范围筛选。默认查询索引，`includeEvidence=true` 直接返回匹配原件。使用公共 `CursorPage`，每页默认 25 条，最多 100 条。保留筛选与 `throughId`，用 `nextAfterId` 更新 `afterId`。`evictedThroughId` 表示宿主淘汰边界，超过请求起点时该范围可能不完整。按 ID 读取仍应用相同筛选。
- **输出预算**　每页最多返回 16 KiB 原件数据，索引、JSON 转义及 SDK 的协议包装另计。`budgetLimited` 标识预算导致的提前分页或分段。首条即超限时先返回最多 4096 字节的 JSON 片段，后续按该记录的 `id` 与 `fragment.nextOffset` 续读。记录游标与原件内部偏移独立，读取不会重采或更改存档。
- **身份与隔离**：Agent 证据以 `InstanceId`（启动代次）区分，PID 复用不会串到旧实例；CLR 证据以会话 `SessionId` 区分。记录只保存已实际采集的结构化观察及结果；命令票据在入库前清空，截图、静态分析、历史查询本身与传输凭证不进入历史。
- **记录范围**：CLR 侧保存调试工具读取、等待、异常观察等返回证据；Agent 侧保存 find/get/action/input/binding/object/command/wait/visual 等调用结果，以及可判定为 `OutcomeUnknown` 的副作用操作失败。`null`、未采集与读取失败按当时结果分别保留。

## 运行时对象

- **身份体系互相独立**：UI 节点用 `NodeId`（弱引用注册表）、业务对象用 `instanceId:object:id` 引用（每实例最多 1024 条主记录）、CLR 调试句柄与内存地址各用一套标识。对象被收集、引用撤销或实例重启后旧引用失效；登记容量耗尽只限制继续发放对象身份，不对已登记或未登记的对象值做敏感判定或替换。
- **检查入口**：`ui_datacontext`（控件自身/当前 DataContext/父级对照）、`ui_object_inspect`（类型形状、反射成员、通知接口、命令候选；只读元数据不取值）、`ui_object_read`（Path/Field 显式读取，属性与索引器可能执行应用代码）、`ui_object_watch`（属性/集合通知与 DataContext 变化观察）。
- **对象分页**：`AgentObjectPage(Offset, Limit, Returned, Total, HasMore, NextOffset)`——`NextOffset` 非空当且仅当 `HasMore`，字节预算截断按真实首未交付索引给值；结果整体先按骨架计量保证序列化不超预算。
- **命令与票据**：`ui_command_inspect` 可显式调用 `CanExecute` 或准备一次性票据；票据同一 Agent 内约 1 分钟有效、每张只消费一次（`AgentCommandTickets` 构造可注入 `TimeProvider`，internal 可选参数，生产默认系统时钟）。消费时校验根见证与关联：WPF 用 `PresentationSource.FromDependencyObject`、Avalonia 用 `TopLevel.GetTopLevel(visual) is { PlatformImpl: not null }`，`CanExecute` 后重核关联与根，`Execute` 前再核截止与路由目标根；非 UI 适配器默认根为自身、永不误判 `Detached`。`ui_action verb=command` 走独立动作路径，在查询前与执行前各有独立附着检查点，并在进入 CanExecute 与 Execute 前复核请求取消/绝对截止（进入 Execute 后超时只停止等待，不宣称未执行）。
- **代码身份**：运行时成员给 MVID、模块路径、定义 token 与加载上下文；宿主只对根对象类型与命令实现做磁盘 PE 核验，普通成员按候选对待。

## 进程内 API

- **Core 抽象**：`IAgentTarget`（find/action/input/get/screenshot/binding 系列，可选运行时日志 collector）、`IAgentWaitTarget`（单次条件样本）与 `IAgentRuntimeInspectionTarget`（运行时对象与命令检查；带默认实现，无 UI 树的适配器以自身为稳定根）。运行时日志和 `wait-sample` 均是短请求；未声明能力的旧 Agent 经真实 IPC 返回 `Unsupported`，不执行目标业务逻辑。
- **框架适配**：`WpfAgentTarget` 与 `AvaloniaAgentTarget` 实现对应能力接口。读取框架 UI 状态经 `RunOnUiAsync` 投递到目标 UI 线程。取消时尝试 `Abort` 尚未出队的操作。操作已经开始时，取消只结束等待，服务端映射为 `OutcomeUnknown`。
- **交互目标和机制**：`ui_action node` 绑定实例与节点。`ui_action`、`ui_input` 各自使用一个绝对截止时间覆盖实时定位和副作用 IPC。直接命令返回 `ExecuteReturned`，`raise-click` 只派发 Click。`ui_hit_test` 提供点位只读命中，Avalonia 的 `ui_wheel_event` 在同一 Dispatcher 回调中复核 `expectedHit`，相等后派发单次路由事件并返回实际命中与根。[使用说明](../README.md)
- **接入入口**：显式接入（WPF `UseSharpSightAgent` 链式入口 / Avalonia `AppBuilder.UseSharpSightAgent`）与自动接入（Startup Hook：宿主预检可行性后经 `DOTNET_STARTUP_HOOKS` 注入 `agents/SharpSight.Agent.StartupHook.dll`，后台探测框架就绪后排队初始化；不对已运行进程补注入）。
- **宿主侧消费**：`Services.AgentUi` 负责实例解析、节点快照与调试暂停检测；`ui_*` 工具与 `screenshot` 只经它调用进程内 Agent，快照与已知实例缓存均有界（128）。
- **UI 深度诊断**：`IAgentVisualDiagnosticsTarget` 提供布局、属性来源、外观和资源声明的类型化读取。`AgentServer.VisualDiagnostics` 核对能力及参数，在现有 Dispatcher 与截止时间机制内调用适配器。两套适配器使用当前根和已有节点注册表完成附着校验。宿主通过同实例节点引用暴露四个工具，检测 CLR 暂停并保护输出字段。诊断结果随单次请求返回。
- **运行时框架日志**：`ui_runtime_logs` 的启停状态、512 条有界历史、聚合计数、筛选、游标及淘汰边界由 Core 管理。WPF 被动挂接公开 `PresentationTraceSources`；Avalonia 包装实际 `Logger.Sink` 消费链。采集不启用应用日志、不改变原 sink 的等级决策，通道替换或不可用会由状态说明。

## 绑定与观察的实例范围

- **绑定错误历史按实例（InstanceId）持有**：`ui_binding_errors(action=start/query/stop)` 启停采集；容量 256 条聚合条目，重复错误保留记录 ID、累计次数与首末时间，增量查询用 `NextCursor` 翻页、`EvictedThrough` 报告淘汰边界。Agent 重启即换实例标识与游标，历史不跨重启。WPF 走 `PresentationTraceSources.DataBindingSource` + `Validation.Error`，Avalonia 走公开 `Logger.Sink`（应用保留对 sink 的控制权）。
- **观察名额按作用域共享**：`MaxPropertyWatches = 4`，名额表按 `ObservationScope`（同一框架 Dispatcher）在**全部代次间共享**，node 域与 object 域合计计数；槽键 `SlotKey(Generation=instanceId, Domain, NodeId, Key)`。`property-watch`、`object-watch`、`datacontext` 观察共用同一生命周期骨架（占名额 → UI 线程建立订阅 → 按时长/截止等待 → 收尾退订）：只有确认退订（或确认 Dispatcher 已终止）才归还名额，退订失败保留清理所有权并单飞重试。观察时长限 100–15000 ms、变化样本上限 100。
- **实例内 Binding 历史的现行合同**见[运行时绑定诊断](runtime-binding-diagnostics.md)；宿主级运行时证据历史已由 `RuntimeHistory` 承接（见上文），两者按采集来源和身份分别维护。

## 执行管道与 MCP 返回形态

- **缓存接入**：反编译与元数据工具共用 `AppServices.Cache`；缓存键、文件指纹失效与重建规则见上文「公共技术模块」。`cache_stats` 输出占用、命中率与条目明细。
- **执行管道**：`ToolPipeline` 顺序为缓存命中 → 并发单飞回源（同 key 只启动一次进程内反编译）→ 格式化；超时/取消/错误提示（`IsErrorResult` 七类前缀）一律不入缓存、可重试。
- **输出预算与分页**：默认返回前约 8 KB，`lines="start-end"` 分页（单次约 32 KB）；反编译总量超 64 MB 时返回改用 `decompile_to_dir` 的提示且不入缓存。结构化侧另有对象分页（上文）与绑定错误游标分页；头部信息块、`#MEMBER` 分隔行与 `（无）` 占位由 `OutputFormatter`/`SectionBuilder` 统一生成。
- **元数据定位**：`signature` 的成员 token 与多重结果的 `#MEMBER` 分隔行可用于精确回查。超过适用成员匹配限额时只列签名，未解析 IL 会附结构参考提示。调用方式见[用户说明](../README.md#核心约定)。
- **工具合同**：官方 SDK 通过参数签名生成 Schema，并注入请求上下文与取消令牌。必填、可空及默认值各自表达约束。多数工具返回文本，`runtime_history` 返回结构化原件，`screenshot` 可返回原生 image 块，大图或指定 `filePath` 时落盘返回路径。

## MCP 暴露与传输（Phase 08 现状）

- **stdio 是唯一传输入口**：宿主使用 `WithStdioServerTransport`，不注册 HTTP、SSE 或其他传输；stdout 只承载 MCP 协议帧，日志统一走 stderr。
- **服务端能力族裁剪已移除**：不存在 `--features`/环境变量白名单、工具注册过滤或按族拼装的握手文本。宿主用 `WithToolsFromAssembly` 注册全部 `[McpServerToolType]`，`HandshakeText.Build(updateReport)` 恒输出完整触发条件。
- **能力核验在调用时进行**：目标运行环境、Agent 是否接入、框架能力与操作授权仍逐次校验；未满足时返回可辨别的边界或不支持结果，不以注册过滤代替真实能力检查。
- 客户端渐进发现（如 Code Mode）与服务端注册相互独立；服务端不提供自定义工具搜索、动态注册或通用披露框架。
- CLI 执行路径不经过 MCP 工具注册，也不受上述暴露层约束。
- **目标子进程 stdio 与所有权**　`debug_launch`、`ui_launch`、`-dbg` 重定向三根标准流，关闭 stdin 写端提供 EOF，独立排空 stdout/stderr，避免目标消费宿主协议输入。CLR 启动失败只收尾本次启动，成功后交给活动会话。
- **首次执行**　`debug_launch` 与 `-dbg` 在 Windows 挂起创建目标，仅继承指定标准句柄。先注册 CLR 启动回调再恢复主线程。在回调返回前附加，有可解析托管入口时先登记临时断点。放行回调后运行至该入口，确认停点、摘除临时断点并记录序号才发布会话。启动钩子可在此期间执行。无法解析入口时保留启动期冻结，已解析但未确认停点时启动失败。CLR 和入口等待共用截止时间，已执行的原生调用及清理可能超过预算。模块尚未加载时可按 token 登记断点，模块加载后尝试绑定。核实首次执行需要对应断点的命中事件、栈和参数。

## 调试数据与凭证

- 调试工具返回应用的可观察原值与结构化证据。属性名、控件名、AutomationId、密码显示模式和敏感词均不决定是否隐藏值。密码控件的树文本、显式读值和被动等待沿用同一数据披露边界。IPC 认证凭证、会话身份和应用 Getter 的显式调用约束仍由各自边界负责。AI 客户端可能把应用数据传给远程模型。
- `debug_timeline(kind=act)` 的 `ui_input` 参数摘要保留请求值。空串表示请求清空，超长文本保留有界预览和原长度。未执行的请求也可能留下参数摘要，确认写入须检查操作状态并读取目标值。工具结果和目标侧回执不主动回显输入参数。
- **保留 MCP 自身凭证的轻量保护**：Agent 发现文件中的 token 只用于命名管道握手，不出现在工具结果；管道使用当前用户 ACL。目标应用自身持有的密码、密钥等不因调试被自动清洗。
- 调试结果可能包含应用的敏感信息，AI 客户端可能将其发送给远程模型；使用者需自行判断是否读取或外传。该披露同时写在[用户说明](../README.md#核心约定)。

## UI 与 CLR 分离

- `ui_*` 与 `screenshot` **只**经进程内 Agent 执行，不存在外部 UIA、物理输入或桌面截图回退；未发现 Agent 时返回「未发现可用 Agent，无法确认是否已注入」，不以其他通道冒充结果。
- UI 工具不要求活动调试会话；但目标进程被 CLR 调试器暂停时（初始冻结/断点/异常），`AgentUi.DebuggerPausedReason` 返回限制说明并要求先 `debug_continue`，**不自动继续被调试进程**。
- `debug_*` 走 Session/Engine（ICorDebug），不依赖 UI Agent；`screenshot` 独立于调试会话、不写 Manager 动作日志；`ui_launch` 与 Startup Hook 只在启动路径接入 Agent。全部正常能力在 MCP 面统一注册，不再按工具族过滤。
- `debug_exceptions(action=observe)` 显式启用有界的 CLR 异常阶段记录。`status` 从引擎取配置，从 Session 事件环形缓冲取留存历史，并报告淘汰计数。`debug_timeline(kind=obs)` 返回观察摘要。first-chance 异常停点仍由 `action=set` 的匹配过滤器控制。`debug_wait` 使用调用时的会话，截止或取消结束等待，会话变更时返回重新查询的提示。
- `ui_wait` 由宿主使用短 `wait-sample` IPC 轮询；Agent 每次只取一个样本，不持有长等待 worker。支持出现、消失、属性精确相等及相对真实基线变化。消失只接受完整全根扫描的零匹配；截断、枚举上限、暂停、暂时不可读与异常均为 Unknown。`changed` 固定首次唯一匹配节点 ID；节点重建不会替代原节点。所有采样共用宿主绝对截止时间，超时按最后一次三值观察区分已知未满足与 Unknown。若其他操作复用单连接且前序请求尚未返回，该连接的 worker 串行执行，因此后续请求会排队；客户端连接和并发口径见下文「协议与并发生命周期」。
- 元素截图以相同实例的 `index+frameId` 使用 `ui_find` 快照。无 `frameId` 的名称查找使用实时树；过滤或截断结果不足以证明全局唯一。原生子表面可能未被框架渲染捕获。
- 进入业务代码后的取消/超时只放弃等待；`Dispatched`/`ExecuteReturned` 只证明派发/返回，业务完成须 `ui_get`/`ui_wait` 独立核验。

## CLI 与 Agent 边界

- **CLI 不经过 MCP 暴露层**：`-a`、元数据参数、`-c` 与 `-dbg` 在命令行模式下直接复用反编译/元数据管道、校验与 Session/Engine；不加载 MCP SDK 工具层，不调用进程内 Agent，也不要求目标应用已接入 Agent 或 Startup Hook。
- **`-dbg` 是独立的一次性调试驱动**：自建 `DebugSessionManager`，经 `LaunchAndAttachAsync` 与事件流完成「附加 → 设断点 → 继续 → 等待命中 → 读帧 → 收尾」，不经过宿主的单例 Manager、动作日志或 RuntimeHistory。
- **Agent 入口只在 MCP 侧**：`ui_*` 与 `screenshot` 只经进程内 Agent；`ui_launch` 与 Startup Hook 只在应用启动路径接入 Agent。CLI 不提供 UI 自动化入口，也不向其启动的进程注入 Hook。

## 调试执行与生命周期

- **取消启动**　挂起阶段取消可先注销再放行。恢复主线程后，DbgShim 注销只对当时已存在的继续事件发信号，还会停止等待运行时的辅助线程。过早注销可能让随后加载的 CLR 永久等待。原生 DbgShim 只保存回调函数指针，不构成托管引用：回调委托在注册前加入进程级保活集合，仅在注册失败或注销确认成功后释放。若启动等待已取消或超时且回调尚未进入，注册转入管理器计数的放弃注册集合（`_abandonedRegistrations`，数量可经 internal 计数 `PendingAbandonedRegistrations` 观察）；记录持有 Gate 与独立退出探针，调用方无需等待收尾。回调进入或目标退出任一发生后统一尝试注销：成功则释放回调委托与 Gate；失败记入动作日志（附 token），回调委托继续保活、Gate 不释放，使可能进入的原生回调仍可使用；无论成败都从集合移除并释放退出探针。正常收尾注销失败时同样保留回调委托与 Gate。管理器关停只清空待处理集合计数、不逐条等待原生注销，也不取消在途收尾；在途收尾继续等待运行时回调或目标退出后尝试注销，回调委托由进程级集合保活。目标一直存活且不加载 CLR 时，放弃注册与其回调保活持续至目标退出或进程结束。

- **引擎手动启动**　直接调用 `DebugSession.LaunchAsync` 时，启动通知事件由调用方持有，CLR 继续事件句柄则归 `EnumerateCLRs` 的枚举结果所有。`CloseCLREnumeration` 会关闭这些句柄，且不会唤醒运行时。必须在关闭前向有效的继续事件发信号，附加失败时也要放行。测试须核对断开后短目标能自行跑完，单看会话已移除无法发现目标仍在等待。

- **单线程 ICorDebug 纪律**：全部 ICorDebug 调用在一条专用 MTA 后台线程；引导完成后同一线程转命令泵，事件处理与命令执行串行，避免并发 Continue。ICorDebug 回调线程只入队，不在回调线程自行继续被调试进程。
- **命令投递与取消**：外部命令经队列投递，带取消与超时。取消只对「尚未开始执行」生效——此时抛 `DebugCommandCanceledException`（继承 `OperationCanceledException`），宿主可如实返回「已取消、未执行」；命令一旦开始执行，取消不再改变结果，调用方等待真实完成或失败，不伪报「未执行」。
- **释放与断开**　ICorDebug 的断开和清理由专用 MTA 线程执行。为降低目标异常退出风险，已发布停点处禁止直接 detach。引擎先清过滤与断点、恢复执行，再按同步要求断开。若再次停住则重试，耗尽后报告未确认。单凭未运行状态无法区分已发布停点与 Continue 后的短暂同步窗口。排队命令退出时必须执行或明确失败。泵退出、目标已断开或退出、ICorDebug 接口清理是分别核对的事实，不能凭释放方法返回推断全部原生引用已回收。
- **宿主所有权**　显式断开失败时保留活动会话供重试。强制重置和宿主退出先移除会话，再请引擎执行有界断开。即使清理报错，也释放宿主持有的启动句柄和管道。重置不终止目标，活动会话为空不能证明目标已断开。替换会话时旧引擎独立收尾，观察者异常不会取消已完成的交接。
- **释放确认**　外部并发调用共享首次释放结果。泵线程内重入只能登记停止，以免等待自身退出。泵超时后即便稍后实际断开，重复释放仍报告首次未确认，需从目标独立核实。操作系统确认目标退出时，CLR 调试列表中仍可能有该进程。已附加目标只有成功断开或收到 CLR `ExitProcess` 回调后才允许清理 ICorDebug 接口。退出回调直接通知专用 MTA 线程，无需泵继续消费事件。等待超时跳过接口清理并报告未确认。已包装的 COM 引用由运行时管理，不能再对其 `Raw` 手动释放。
- **断开时目标已退出**：继续后立即退出、退出回调尚未派发的目标，`Stop`/`Detach` 会返回「进程已终止/未同步」类错误；必须用 ICorDebug 确证或目标进程存活证据区分「已退出、无可断开对象」与真失败，真失败如实上报。
- **终止目标**：引擎终止要求进程已停；launch 会话在引擎终止失败时可用 OS 进程句柄强制结束兜底，attach 会话无句柄则如实报失败。
- **写值失败分层**：写前校验/类型/转换失败抛普通 `InvalidOperationException`（未写入）；写已执行但写后回读失败抛 `DebugPathWriteCommittedException`（已写入，不可按未写处理或重试）；排队未开始被取消抛 `DebugCommandCanceledException`（未执行）；采集停点之后进程已继续或停在别处时写命令被引擎拒绝，抛 `DebugPathWriteNotExecutedException`（未执行）。
- **写值绑定停点身份**：引擎为每次进/离停点维护单调停点序号，随停点事件下发到会话快照；写值调用携带采集时的序号，命令真正执行时比对不一致即拒绝。宿主侧的「仍在停点」检查只是投递前快照，不能替代泵内比对（写命令可能与 continue/单步同时排队，且新停点可能含同名变量）。
- **停点求值原子性**：含路径的表达式整条压进一条命令、在同一停点快照内完成，多次解引用不被排队的 continue/单步改变停点帧。纯字面量表达式不占用泵命令。
- **事件发布与身份**：事件 `SessionId` 由会话门面生成并注入引擎，引擎不自造会话身份。未接入事件汇时事件写可回放 Channel；接入汇后事件只走汇、不再写 Channel，避免无消费者的累积。

具体的泵循环、命令状态机与释放顺序由当前实现决定，本文只记录对外可证实的约束。

## 协议与并发生命周期

- **传输**：进程内命名管道（默认名 `sharpsight.agent.<pid>`，`CurrentUserOnly`）+ JSON 行协议；握手出示发现文件中的 32 字节随机 token（固定时间比较），握手超时 3 s。版本不符拒绝连接。
- **限额**：请求行 ≤ 1 MB、响应 ≤ 16 MB（截图 base64）、请求 Id ≤ 128 字符；属性名/路径 ≤ 256 字符。
- **服务端每连接一对 reader/worker**：reader 有界读取、处理 `cancel`、检测断线；队列有界（`MaxPendingRequests = 32`，满即拒绝以保证 cancel/断线仍可处理）；worker **串行**执行并在出队与真正执行前复查绝对截止（`DeadlineUtc`），避免 CLR 暂停恢复后执行过期请求。同连接已完成 Id 走有界 LRU 去重表（默认 256，超限最旧可复用；**不承诺跨连接 exactly once**）。连接空闲 30 s 关闭，响应写入 5 s 超时；断线时先收尾 writer，再取消全部排队及执行中请求。
- **Outcome 语义**：`Completed`/`Dispatched`/`Unsupported`/`Rejected`/`Failed`/`OutcomeUnknown`/`NotExecuted`/`Expired`/`Canceled`，`Started` 仅为中间响应。已开始执行后的取消/失败返回 `OutcomeUnknown`，只有确认未开始才回 `NotExecuted`/`Expired`/`Canceled`。
- **客户端**：每次调用短连接。同 `InstanceId` 经引用计数 gate 串行（上限 512、无持有者时回收），`property-watch` 和 `object-watch` 使用独立连接，以便观察期间其他调用继续驱动实例。观察取消用独立、有限的预算等待回执。回执确认服务端已发出取消，订阅仍由观察任务负责清理。只在确认退订或 Dispatcher 终止后释放名额。无法确认已发请求的结果时返回 `OutcomeUnknown`。
- **异步与资源所有权**：调试、反编译、Agent IPC 与等待均使用原生异步 API；跨 IPC 的操作携带绝对截止时间，并在排队、真正执行和进入业务回调前按可行边界复核。宿主退出时先断开调试会话（不杀目标），再释放反编译缓存与运行时历史；后台更新检查与事件消费任务必须有界收尾或显式观察，不留下无人持有的 fire-and-forget。

## 版本现状

| 项 | 现状值 | 出处 |
|---|---|---|
| 宿主包 `DotNetDebuggerMcp` | **2.6.1** | `src/DotNetDebuggerMcp/DotNetDebuggerMcp.csproj` 的 `<Version>` 与 `.mcp/server.json` 同步 |
| MCP C# SDK | **`ModelContextProtocol` 2.4.1** | 宿主、`DotNetDebuggerMcp.Client` 与宿主测试项目统一为 2.4.1；独立合同宿主 `tests/Fixtures/SdkContractHost` 同版本，`SdkContractTests` 经真实 stdio 覆盖必填/可选、原生类型、可空与显式 null、`structuredContent`/`outputSchema`、`IsError` 与取消传播。完整回归与真实客户端验收状态见[开放问题](planning/open-questions.md)。 |
| `SharpSight.Agent.Core` | **0.2.1** | `src/SharpSight.Agent.Core/SharpSight.Agent.Core.csproj` |
| `SharpSight.Agent.Wpf` | **0.2.0** | `src/SharpSight.Agent.Wpf/SharpSight.Agent.Wpf.csproj` |
| `SharpSight.Agent.Avalonia` | **0.2.0** | `src/SharpSight.Agent.Avalonia/SharpSight.Agent.Avalonia.csproj` |
| Agent IPC 协议 | **`AgentProtocol.Version = 7`** | `src/SharpSight.Agent.Core/AgentProtocol.cs`（版本不符拒绝连接） |

上表记录当前源码版本。Phase 09 的发布目标见[开发路线](ROADMAP.md#phase-09--发布与分发验证)。

## 实际包路径与运行时文件

| 内容 | 现状 |
|---|---|
| 宿主包 | `DotNetDebuggerMcp`（`PackAsTool`、`PackageType=McpServer`、MIT），版本见上节；包内含 `.mcp/server.json` 与根 `README.md`；平台标识 TFM 用两段 MSBuild Target hack 绕过 NETSDK1146（升 SDK 须重验 pack→install→run） |
| Agent 包 | `SharpSight.Agent.Core` / `.Wpf` / `.Avalonia` 均 `IsPackable`（R1 验证链 pack 三个包并被消费夹具逐字节比对），版本见上节 |
| StartupHook 包 | `IsPackable=false`，不独立发包，随宿主分发 |
| 宿主输出/发布布局 | `AgentPayload` 把三个 Agent 项目产物放到 `agents/`、`agents\wpf/`、`agents\avalonia/`（CopyToOutput/Publish、`ExcludeFromSingleFile`）；运行时 Hook 路径 = `AppContext.BaseDirectory/agents/SharpSight.Agent.StartupHook.dll` |
| 发现文件 | `%LOCALAPPDATA%\SharpSight\Agent\instances\`（`SHARPSIGHT_AGENT_DIR` 可覆盖），每实例独占文件、含 token，依赖当前用户 ACL |
| 更新检查缓存 | `%LOCALAPPDATA%\DotNetDebuggerMcp\update-check.json`（成功 TTL 24 h / 失败 1 h），版本清单查 NuGet flatcontainer |

Phase 09 已验证隔离安装后的十格矩阵和三个 Agent 载荷的字节一致性。普通构建使用项目输出，正式宿主组包时由 `ReleaseAgentPayload` 提供对应版本的 NuGet 程序集。来源和字节核对见[工程与验证](development.md#工程与验证)。

## 边界

本页不承诺任何目标形态：多数工具的 `Task<string>` 返回、按实例的 Binding 历史、`runtime_history` 的当前记录范围等均为现状而非最终规范，Phase 08 收尾与 Phase 10 审查仍可调整。尚无实测证据的事项以[开放问题](planning/open-questions.md)为**可点入口**（长期维护），其本地归档正文为 `.review/phase-roadmap-rebaseline/KNOWN_ISSUES.md`。
