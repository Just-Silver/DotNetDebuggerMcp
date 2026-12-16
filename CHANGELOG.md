# Changelog

本文件记录 ILSpyMcp 各版本的变更，格式遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本遵循[语义化版本](https://semver.org/lang/zh-CN/)。

版本段对应 GitHub Release 的批次号，包含宿主更新时与宿主版本一致。各 Agent 独立维护版本。未发布的变更统一记录在 `[Unreleased]`，发布时再转为带日期的版本段落。

本文件面向包使用者（agent 与 CLI 用户），只记录使用者可见的变更（新功能、行为变化、破坏性变更、可感知的修复、默认值/参数描述变化）；内部重构、实现细节、测试改动等一律不记录，请查阅 git 提交历史。

## [Unreleased]

## [2.6.1] - 2026-12-17

### Fixed

- MCP 握手和工具描述现在同时说明 Startup Hook 自动接入与 NuGet 显式接入。已调用 `UseSharpSightAgent()` 的运行中应用可直接用 `ui_instances` 发现，无需重启或再次注入。
- `ui_instances` 区分未发现实例和筛选条件无匹配。启动预检与初始化失败时保留具体原因，并提示如何检查相应接入方式。
- `SharpSight.Agent.Core` 0.2.1 改进初始化失败提示。WPF 和 Avalonia 适配器沿用 0.2.0，Agent IPC 协议保持版本 7。

## [2.6.0] - 2026-12-16

### Breaking

- **MCP 工具合同**。宿主与 Client 使用官方 C# SDK 2.4.1，工具目录和输入绑定由 SDK 生成。移除能力族裁剪。`ui_wait` 使用原生 JSON 标量，`debug_launch.commandLine`、`debug_attach.processId`、`debug_session.action` 和 `debug_set` 的路径及值按必填项公开。
- **调试数据披露**。调试结果保留可观察的应用原值。IPC 自身凭证与命令票据继续由相应边界保护。

- **UI 调试与截图仅支持 WPF/Avalonia 进程内 Agent（D35）**：移除外部 UIA、系统物理输入及桌面/显示器/前台/外部窗口截图，删除 `SharpSight.UiAutomation`、FlaUI/`Interop.UIAutomationClient`、`SharpSight.Capture` 依赖，不保留 `backend`、`allowPhysicalInput`、`clickPoint`、`allowDesktopFallback` 参数。纯 CLR 调试和反编译不要求 Agent。
- **交互语义与协议**。移除 `ui_action` 的 `pointer-events`。`raise-click` 提供单次 Click 路由事件。Avalonia 的 `ui_wheel_event` 需要同实例的 `expectedHit`。宿主和 Agent 均使用 IPC v7。

### Added

- `runtime_history` 支持按实例、种类和时间等条件直接读取匹配原件。使用 `includeEvidence=true` 获取内容，超出单次预算的原件可分段续读。

- **运行时证据历史**。`runtime_history` 从宿主有界内存按目标实例查询结构化证据索引和原件。历史随宿主退出释放。

- **运行时框架日志**。`ui_runtime_logs` 显式启停并查询每个 Agent 实例的有界历史，支持级别、类别、来源、文本、时间和游标筛选，结果报告历史淘汰。WPF 观察公开 `PresentationTraceSources` 实际送达的事件，Avalonia 观察实际送达应用 `Logger.Sink` 的记录。采集沿用应用日志配置。
- **UI 条件等待**。`ui_wait` 支持控件出现、消失、属性精确相等及相对真实基线变化。只有完整全根扫描的零匹配才能确认消失。等待输出末次样本并区分已知未满足、Unknown、取消、目标失效和进程退出。
- **CLR 异常阶段观察**。`debug_exceptions(action=observe|unobserve|status)` 提供独立于 first-chance 停点过滤的阶段记录与查询。捕获 500 条后自动停止。`debug_timeline` 新增 `kind=obs`，状态和时间线会报告事件历史淘汰。
- **运行时对象与命令诊断**。`ui_datacontext` 按节点读取控件与父级 DataContext 证据并给出可下钻的对象引用；`ui_object_inspect`/`ui_object_read` 在节点与对象引用间二选一，检查成员结构与按路径读值（默认非求值，显式 `path`/`field` 才读成员）；`ui_object_watch` 有界观察属性/DataContext 变化并保留退订状态约定。`ui_command_inspect` 默认只发现命令槽，`canExecute`/`prepareExecution` 显式开启才调用 `CanExecute` 或准备一次性票据（约 1 分钟、每实例 64 张、每次消费均取走票据）；节点命令执行前核对控件及路由目标仍在原 UI 根，`CanExecute` 后再核对关联，已脱树或迁移的目标不调用 `Execute`。显式 Getter/`CanExecute` 可能有业务副作用；`TicketUnavailable` 只确认本次未调用 `Execute`，`OutcomeUnknown` 先独立核验业务状态，不自动重签执行；新票据不保证业务幂等。`ui_command_execute` 的 `instance` 必填（票据前缀与实例不一致拒绝发送）。原始 `path`/`property`/`scalar` 与票据不写入宿主日志；`Dispatched` 后用 `ui_get/ui_wait` 核验；旧 Agent 返回 `Unsupported`。
- **绑定与属性诊断**。`ui_binding_inspect` 按节点及框架属性检查绑定、有效值来源和公开验证错误，支持显式检查当前 DataContext 的 CLR 路径。`ui_binding_update` 可分别请求源或目标更新，`ui_property_watch` 可有界追踪有效值变化。WPF 与 Avalonia 保留各自原生证据，无法确认的实际源及状态显示 `Unknown`。
- **运行期间的绑定错误历史**。`ui_binding_errors` 可启停采集、查询通道状态、按目标筛选和按游标增量读取。错误详情按结构化字段记录。历史不随控件绑定恢复而清除，只保留当前 Agent 实例的有界记录。
- **CLR 断开调试**。消除附加后立即断开时可能出现的 `CORDBG_E_PROCESS_NOT_SYNCHRONIZED`，目标应用在成功断开后继续运行。
- **Startup Hook 自动接入（WPF / Avalonia）**：`ui_launch` 普通启动，或 `debug_launch(agent=true)` 随 CLR 调试启动，无需改动、重编译目标项目；保留显式 NuGet 接入。Avalonia 11.3 与 12.x 共用 Agent，不替换应用的框架依赖。
- **运行时 Agent（WPF / Avalonia）**：新增 NuGet 包 `SharpSight.Agent.Wpf`、`SharpSight.Agent.Avalonia`（及共享 `SharpSight.Agent.Core`）。应用显式调用 `UseSharpSightAgent()` 后，`ui_find`/`ui_action`/`ui_input`/`ui_get`/`ui_wait` 自动优先走**进程内**框架能力：读视觉树/属性/数据绑定、执行 AutomationPeer/`ICommand`/路由事件、原生离屏截图。不移动系统光标、不切换前台；WPF `UpdateSourceTrigger=LostFocus` 的绑定通过 `BindingExpression.UpdateSource()` 提交，不依赖失焦。
- **`ui_instances` 工具**：列出已注入 Agent 的应用实例（pid/进程名/框架/窗口标题）；多实例用 `instance=pid` 精确指定，避免串线。
- **精确动作目标**。`ui_action` 支持 `ui_find` 返回的实例节点引用 `node`，实时定位与动作共享截止。`verb=command` 可选 `commandName` 并在命令返回后报告 `ExecuteReturned`。`ui_get what=binding` 读取绑定及校验信息。
- **`screenshot(mode=window|element)` 对已注入应用使用框架原生渲染**：支持窗口被遮挡、非前台、最小化时截到真实内容；`HwndHost`/`NativeControlHost` 等原生子表面可能空白，失败直接返回能力限制，不回退桌面截图。
- **`ui_*` 与 CLR 调试暂停联动**：目标进程停在断点/异常时直接返回「请先 debug_continue」，不无限等待、不自动继续进程。
- **进程内 IPC 执行结果**。请求带 `Id` 与绝对截止时间，支持排队及执行前取消、`Started` 中间响应和取消回执。结果无法确认时返回 `OutcomeUnknown`，由调用方先核验实际状态。`Dispatched` 表示已派发，业务完成仍需验证。
- **实例身份改为 `InstanceId`**：每次启动生成随机 `InstanceId`（PID 仅作辅助），`ui_instances` 输出 `instance=<InstanceId>`；`instance` 参数接受 `InstanceId` 或 pid。显式 `instance` 未找到 Agent 时报错且**不回退**外部 UIA；`process` 与 `instance` 不一致时报错；token 不再作为实例搜索键。发现仅代表实例存在，不代表连接已验证；启动早期缺少发现证据不等同于未注入。
- **`ui_find` 新增 `tree` 与 `allRoots`**：`tree=visual|logical|semantic`（semantic 过滤装饰元素），`allRoots=true` 枚举全部窗口/Popup/独立可视根；节点输出补充 `parent/depth/root/topLevel/tree`。
- **`ui_hit_test` 只读命中测试**：WPF/Avalonia 都可按 `ui_find` 返回的节点引用查询局部坐标的实时命中；使用当前可视根，不派发事件或操作真实设备。
- **Avalonia `ui_wheel_event`**。按局部坐标复核实际命中，与 `expectedHit` 一致时派发一次 `PointerWheelChanged` 并返回 `Dispatched`。返回根与实际命中，偏离时返回 `Rejected`。WPF 返回 `Unsupported`。
- **自动接入诊断更准确**：区分等待、排队、初始化、失败及取消。对已有兼容依赖尝试原地复用，不重试应用自己的显式初始化失败；无法安全复用时明确报告跳过。支持 Avalonia 内置桌面生命周期中实际打开但未设置为 `MainWindow` 的窗口。
- **前台/焦点显式授权**：`focus`/`windowstate` 及其他可能改变真实前台或键盘焦点的操作默认拒绝，需 `allowForegroundChange=true`；该授权不隔离业务代码副作用。`ui_input` 的**空字符串表示清空输入框**（是否允许由控件决定）。
- **`screenshot` 能力边界**：Agent 原生截图失败时**不**降级到通用桌面截图（避免截到遮挡/错误窗口）；不再提供 `allowDesktopFallback`，也不提供 `screen`/`display`/`region`/`foreground`/`hwnd`/`clientArea`/`includeCursor`/`list-displays`/`list-windows`。原生子表面可能空白，结果返回明确限制。
- **真实像素/颜色回归**：新增元素级截图与真实像素颜色断言（不只看文件大小/PNG 头），并修复元素截图受布局偏移影响导致整张透明的问题。
- **IPC 执行状态保守判定（R2）**：一旦请求开始发送，未收到可信最终响应即返回 `OutcomeUnknown`（不再把「没读到 Started」当成未执行）；只有服务端明确确认未执行才返回 `NotExecuted`/`Expired`/`Canceled`。错误信息附带请求 Id，并提示先查询实际状态、不要直接重试。
- **Dispatcher 取消生命周期修复（R2）**：排队中的 UI 操作在客户端超时/断线时能真正被 `Abort`；已开始执行的操作取消只表示停止等待，不再暗示业务已停止。
- **授权统一（R2）**：`focus`/`windowstate` 等可能改变真实前台/键盘焦点的操作必须经过 `allowForegroundChange` 检查；不再有外部 UIA/物理输入路径需要单独授权。
- **副作用 index 必须带 frameId（R2）**：`ui_action`/`ui_input` 用 index 定位时必须同时传 `ui_find` 的 `frameId`，旧序号不再被静默套用到新快照。
- **截图显式实例与快照一致性（R2）**：`screenshot` 的 `instance` 优先参与 Agent 解析（仅给 instance 也能截图），与 processId/windowTitle 不一致会报错且不回退桌面；节点解析、frameId 校验与结果帧号使用同一份快照。
- **实例缓存有界（R2）**：清理已退出实例的快照/已知实例记录，信号量缓存只在无人持有/等待时回收，重复启动不会无限增长。
- **错误结果保留执行语义（R2）**：`AgentCallException` 的 Outcome 与请求 Id 在 MCP 输出中完整保留。
- **IPC 资源限制（R2）**：握手读写受独立超时约束；已认证连接有空闲超时；响应写入有界等待；队列满立即拒绝；重复请求 Id/非法截止时间被拒绝；取消/断线时释放未出队请求的 CTS。

### Changed

- **第三方许可随包补齐**。宿主包内 `THIRD_PARTY_NOTICES.md` 现收录所分发第三方组件的 Apache-2.0 与 MIT 许可全文及随附通知原文（不再只有组件/版本/许可证名摘要表），再分发宿主包时可直接随包分发该文件。
- UI 自动化与截图仅支持已接入 Agent 的 WPF/Avalonia 进程；未接入进程不再走外部 UIA/桌面截图，已接入应用调用失败时也不回退。
- 已注入应用的 `ui_find` 快照按 `InstanceId` 键控并带帧号；后续带筛选的 `ui_find` 会替换快照，旧 `index`/`frameId` 被明确拒绝，而不是静默套用到新快照。
- 文档：新增运行时 Agent 设计 spec/实施计划；D35 将 UI 自动化与截图收敛为 Agent-only；RDP Child Session 路线按 D34 正式废弃（历史调研保留并标注）。

### Fixed

- 修复 `debug_launch` 和 `-dbg` 可能漏过短目标首次执行的问题。可解析入口时会自动运行到 Main 首指令前，启动钩子可能已经执行。无法确认预定入口停点时报告启动失败。
- 修复在 CLR 启动期间取消调试或等待超时后，目标进程可能一直挂起的问题。取消不会主动终止已创建的目标。
- 继续运行后等待停点时核对引擎序号，避免将缓冲中尚未更新的入口停点误报为业务断点。宿主退出或重置时，即使引擎已断开，也会移除活动会话并释放启动句柄。
- 并发释放调试引擎时共享同一次确认。泵退出超时、目标断开未确认以及已断开后接口清理失败都会报告原因。终止请求与真实退出分别记录。
- 单次反编译结果超过共享缓存预算时仍可分页读取，不再挤走其他缓存。Windows 上替换同长度程序集并保留最后写入时间时，缓存也会核对文件变更时间。

## [2.5.1] - 2026-10-26

### Fixed

- **`ui_*` 失败不再丢失错误码（误诊根因）**：FlaUI 的 UIA 异常（`ElementNotEnabledException` 等）`Message` 恒为空串，真正的成因只在 `InnerException.HResult`。旧实现只取 `ex.Message`，于是禁用控件上的写值/聚焦失败表现为「`SetValue 调用失败：`」——冒号后面什么都没有，无法归因。现在按 HRESULT 译成可操作中文（禁用 / 元素已失效 / 无点击点 / provider 不支持 / 未实现 / 权限不足 等），并附异常类型与错误码。
- **失败引导按成因分流**：此前所有 pattern 调用失败都被追加同一句「若为目标后台/不可见…用 ui_get what=offscreen 确认」，对禁用控件属误导（实测 offscreen 恒为 false）。现在禁用控件引导去确认 `enabled` 并说明常见前置，元素失效引导重新 `ui_find`，provider 未实现引导换驱动路径；仅成因无法识别时才退回原「后台/不可见」提示。
- **`ui_find` 清单标出禁用控件**：`IsEnabled=false` 的控件在行尾追加 `[禁用]`，选 index 时即可看出哪些点不动（此前只能逐个 `ui_get what=enabled` 才能发现）。

## [2.5.0] - 2026-10-25

### Breaking

- **`debug_verify` 工具与场景 JSON 整体移除**：不再提供「一份场景文件跑重编译 + 断点 + 断言 → PASS/FAIL」的一键复验。需要复验时按普通工具组合：`debug_breakpoint` → `debug_continue`/`debug_wait` → `debug_frame`/`debug_evaluate`，UI 部分用 `ui_action`/`ui_input`/`ui_get`/`ui_wait`；防回归断言建议直接写进项目自己的测试。握手与 `--features` 不再提及该能力。

### Added

- **`ui_input` 新增 `commit` 参数（默认 `true`）**：写完把焦点移出目标控件，让「失焦才提交」的绑定（WPF `TextBox.Text` 默认 `UpdateSourceTrigger=LostFocus`）真正拿到新值——此前写入后立刻点「搜索/保存」，应用读到的仍是旧值。代价是这一步会激活目标窗口；只想改控件文本、不动焦点时传 `commit=false`。
- **`ui_action clickPoint=true` 点击前先激活目标窗口**：被遮挡或非前台时，第一次点击不再被系统「激活动作」吃掉（此前可能点在遮挡窗口上）。

### Changed

- **UI 自动化策略调整：功能优先，允许短暂接管焦点**。语义动作仍走 UIA pattern 且默认不改前台；写值提交与真实点击会接管焦点/前台。工具 `[Description]`、握手说明与 README 同步更新。

## [2.4.2] - 2026-10-24

### Changed

- **默认工具面恢复全量**：不传 `--features` 时启用全部能力族（反编译 / 调试 / UI 自动化 / 截图）。`--features` 语义为**白名单**——只注册列出的族，未列出的族不进工具目录、握手也不提。
- **反编译族恒启用、无法关闭**：`--features=` 空串等价于「只启用反编译」；「一个族都不启用」不再是错误配置（该状态已不可达）。

## [2.4.1] - 2026-10-23

### Breaking

- **Web 网页调试展示面完全移除**：`web_open` 工具、`--web` / `--web-port` 命令行参数不再存在，`DotNetDebugger.Web` 库与其测试项目一并删除。agent 调试能力（`debug_*`）不受影响——调试全流程（launch/attach、断点、单步、栈/变量、改值、复验、时间线）与 CLI `-dbg` 一次性调试均照常可用。

### Changed

- **宿主工程承载方式收窄**：不再以 ASP.NET Core Web 项目形态打包，包内不再随附 Blazor 框架脚本、组件库静态资源与 Monaco 编辑器资产（安装体积与文件数大幅下降）。MCP stdio 协议行为、日志走 stderr 的纪律不变。

## [2.4.0] - 2026-10-20

### Breaking

- **工具面重构（53 → 42 个工具）**，工具名与参数名变更（agent 侧契约，破坏性）：
  - 改名：`call_chain` → `call_sequence`、`call_graph` → `call_edges`、`search_string` → `search_literals`
  - 合并：`debug_breakpoint_set|list|remove|clear` → `debug_breakpoint(action=set|list|remove|clear)`；`debug_exceptions`/`debug_exceptions_clear` → `debug_exceptions(action=set|clear)`；`debug_disconnect|terminate|reset` → `debug_session(action=disconnect|terminate|reset)`；`debug_state` → `debug_wait(waitSeconds=0)`；`debug_stack` + `debug_variables` → `debug_frame`；`decompile_to_project` → `decompile_to_dir(project=true)`；`screenshot_displays` / `screenshot_windows` → `screenshot(mode=list-displays|list-windows)`
  - 参数改名：`debug_breakpoint_set.methodToken` → `token`、`debug_breakpoint_remove.breakpointId` → `id`、`debug_step.stepType` → `kind`、`search_literals.search` → `contains`；子串过滤统一为 `contains`：`debug_output.filter` / `debug_processes.filter` / `debug_timeline.filter` / `screenshot.filter` / `debug_wait.outputFilter` → `contains`
  - 必填参数归零：`debug_set`（`path`/`value`）、`debug_evaluate`（`expression`）、`debug_object`（`path`）均带默认值，缺参改为方法体中文提示（原为客户端绑定阶段英文错误）

### Added

- `decompile_il` 支持 `memberName`/`typeName` 定位（与 `decompile_member` 对齐，多匹配列候选）。
- `debug_run_to` 支持 `token` / `moduleName`+`ilOffset` 定位（与 `debug_breakpoint` 四路定位对齐）。
- `screenshot` 新增 `mode=list-displays` / `list-windows` 只读清单模式与 `filter` 参数。

### Fixed

- apphost `.exe`（.NET Core 启动器）返回中文引导并指向同名 `.dll`，不再暴露英文 `PE image does not have metadata`。
- `call_edges`（原 `call_graph`）在结果为空且程序集含 async 状态机时标注「async 方法体内的调用点未收录」，避免误判无人调用。
- `debug_set` 成功文案补「方法入口断点处局部变量尚未初始化，单步后可能被覆盖」。

## [2.3.0] - 2026-10-15

### Added

- **能力族开关 `--features` / `DOTNETDEBUGGERMCP_FEATURES`**：可选 `decompile`/`debug`/`ui`/`screenshot`（逗号分隔）。**默认只启用 `decompile`**——调试 / UI 自动化 / 截图三族需显式开启；未启用的族其工具**不进 MCP 工具目录**、握手简介也**不提及**。只作用于 MCP 面，CLI 执行路径（`-a`/`-l`/`-dbg`/`-c`）不受影响。
- 新增 `debug_reset`：强制释放调试会话（**不杀目标进程**），用于 `debug_disconnect` 失败或会话书签与引擎状态不一致时收口。
- `debug_stack` 新增 `all`：一次列出全部托管线程的调用栈（死锁/卡死排查）。
- `ui_action` 新增 `clickPoint`（默认 `false`）：目标控件无 `Invoke`/`SelectionItemPattern`（如部分 WPF-UI 导航项）时，可显式走真实点击——**会移动光标、注入输入、可能抢前台**。
- `ui_find` 新增 `scope`（限定子树，默认不限）与 `depth`（限定层数，默认不限）：大 UI 树/长列表可缩小枚举范围以免超时。

### Changed

- **默认工具面收窄（破坏性）**：不传 `--features` 时服务器**只暴露反编译/静态分析工具**；要使用 `debug_*`、`ui_*`、`screenshot*`、`web_open`，需在 MCP 客户端配置里给启动参数加 `--features=decompile,debug,ui,screenshot`（或设环境变量 `DOTNETDEBUGGERMCP_FEATURES`）。升级后若发现调试/UI/截图工具「消失」，即为此因。
- **附加/启动后即可读栈**：`debug_attach`/`debug_launch` 后进程冻结期间，`debug_stack`（及 `debug_wait`/`debug_state`）直接可用，无需先 `debug_continue`——修复「附加后读不到栈、无法排查卡死」。
- **重复附加改为明确拒绝**：已有活动调试会话时 `debug_attach` 返回中文提示（先 `debug_disconnect`/`debug_reset`），不再抛出裸 `ERROR_INVALID_PARAMETER`；附加失败的 COM 错误也一并中文化。
- **`ui_action` 命中 legacy 兜底时标注「可能不生效」**：不再对仅暴露 `legacy` 的控件（如 WPF-UI 导航项）报无条件「已 select」假成功。
- **`index` 失效文案纠正**：区分「pid 不符」与「缓存已被后续 `ui_find` 覆盖」，并引导用 `name`+`type` 唯一化定位。
- **`debug_disconnect` 失败不再静默**：断开失败如实上报（不再谎报「已断开」）。
- **`ui_*` 用完释放 UI Automation 客户端**：减少对目标性能观测的扰动；工具说明与握手均声明「性能/卡顿类排查优先用 `debug_*` + 截图」。

## [2.2.0] - 2026-09-28

### Added

- **`screenshot` 工具通用化（阶段一）**：新增寻址模式 `display`（指定显示器，含 `primary`/`left`/`right` 邻屏）、`foreground`（当前前台窗口）、`element`（按 UIA 元素引用截单个控件）、`hwnd`（按窗口句柄）、`clientArea`（窗口客户区）；新增参数 `includeCursor`（叠加鼠标光标）；返回头部新增 `原点`/`帧` 坐标元数据（`screen_x=原点x+图像x`，图像恒为原生 1:1；`帧` 配合 `ui_find`/`ui_*` 的 `frameId` 做旧画面护栏）。`mode` 默认 `auto`（按其它参数推断），`windowTitle=@active` 指当前前台窗口
- 新增可复用能力库 **`SharpSight.Capture`**（WGC+GDI 截图/图像管线）与 **`SharpSight.UiAutomation`**（FlaUI/UIA 元素模型与定位），拆自宿主/Engine，行为不变
- `ui_find` 返回值头部含 `帧: frameId=N`；`ui_action`/`ui_input`/`ui_get` 新增可选 `frameId`（旧帧护栏：非当前帧拒绝并提示重新 `ui_find`/`screenshot`，0=不校验）
- 新增两个**只读发现工具**，补齐 `screenshot` 寻址参数的取值来源（此前无处可查）：**`screenshot_displays`** 列显示器清单（1 基编号/主屏/物理边界/缩放 → 喂 `display`）；**`screenshot_windows`** 列可见顶层窗口（`hwnd`/`pid`/标题/前台，**不限 .NET 进程** → 喂 `hwnd`/`windowTitle`/`processId`；只列**有标题且尺寸 > 0**的窗口——系统 shell 助手/阴影层/零尺寸停车窗等不可寻址目标已过滤）

### Changed

- **`ui_find` 不再列出离屏（`IsOffscreen=true`）控件**（与 `screenshot element` 共用同一过滤、两者 index 保持同源）：清单中既有控件的 `index` 可能因过滤位移，请以新的 `ui_find` 输出为准
- **`screenshot` 落盘位置改为系统临时目录**：默认落盘目录由 `%LOCALAPPDATA%\DotNetDebuggerMcp\screenshots\` 改为 `%TEMP%\DotNetDebuggerMcp\screenshots\`；`filePath` 传**相对路径**时也以该临时目录为基准（此前按进程当前工作目录解析——会把图片写进调用方项目目录）
- **`screenshot` 文档补充能力边界（行为不变）**：`clientArea=true` 说明明确「经屏幕 BitBlt、**不保证遮挡场景**」；整窗回退链说明明确 `PrintWindow` 依赖目标窗口响应 `WM_PRINT`（Chromium 系/游戏等可能画黑或不全）与 `BitBlt` 的遮挡敏感；并注明 WGC 扩展边框与 `GetWindowRect` 的差值**非恒定**、按源分别取矩形（不施加固定偏移）

### Removed

- **`screenshot` 的 `format`/`quality` 参数已移除（破坏性）**：输出**固定 PNG**；传入这两个参数将被忽略
- **`screenshot` 的缩放能力已移除（破坏性）**：`maxDimension`/`maxWidth`/`maxHeight` 三个参数删除，图像**恒按抓取区域原生像素 1:1 输出**（尺寸处理交模型侧，避免"服务器缩一次、模型侧再处理一次"造成坐标口径混乱）；头部随之去掉 `缩放` 行，`原点` 是唯一坐标换算量（`screen_x=原点x+图像x`）

### Fixed

- **`screenshot` 用 `processId` 定位多窗口进程时会截到 1×1 黑图却回报成功**：现按「**非工具窗（`WS_EX_TOOLWINDOW`）→ 有标题 → 面积最大**」择优（此类进程 Z 序最前常是缩略图/任务栏类助手窗），并在头部新增 **`选择:`** 事实行给出所选 hwnd 与尺寸；选中窗口无标题或尺寸过小时另给 `备注:` 告警——便于调用方发现选错目标并改用 `hwnd`
- **`screenshot mode=element` 对无独立窗口句柄的控件（XAML/UWP/WPF/Electron/Web）一律报 `hwnd=0` 失败**：现回退到**元素所属顶层窗口帧**裁剪（Win32/WinForms 控件仍取元素自身根窗）
- **`screenshot` 截最小化窗口不再静默"成功"**：头部注明「目标窗口已最小化——截图为占位/残影画面，非真实界面」（此前会得到 160×28 的标题栏残影却无任何提示）
- **`screenshot` 的 `region` 宽或高 ≤ 0 误报为「格式错误」**：现明确提示「宽/高必须为正整数」（格式本身没错，避免调用方反复改格式）
- **`screenshot` 落盘失败提示中英混杂**：改为「落盘失败（原因）；已改为内联返回图片，可改用可写路径或去掉 `filePath` 重试」
- `screenshot` 的 `timeoutSeconds` 超出 0-30 时静默夹取 → 现在头部注明已按夹取后的值处理
- **`screenshot` 的 `element` 序号与带过滤的 `ui_find` 序号不同源、会静默截到别的控件**：说明已明确「序号必须是**无过滤** `ui_find` 的 index」并推荐用控件名/AutomationId（消除原说明「建议先用 ui_find 取 index」的自相矛盾）
- **失败的 `element` 查找会把全局帧号推进数十**（内部 50ms 轮询每次调用都产帧）→ 现在**仅成功定位后**产一帧，一次拼错控件名不再让刚取得的有效 `frameId` 失效
- **最小化窗口抓取失败时误导性归因「无桌面会话（服务/无头环境）」** → 改为「目标窗口已最小化，无法抓取：请先还原（`ui_action` verb=windowstate windowstate=normal）或改用 mode=screen/region」
- **最小化主窗被多余备注「尺寸极小，可能不是目标主窗」** → 已最小化时不再报（最小化尺寸必然小），仅保留「目标窗口已最小化」
- **`screenshot_displays` 缺说明承诺的「缩放比」**（100% 时被省略）→ 现在总是输出
- **`windowTitle="@active"` 特值大小写敏感** → 改为大小写不敏感（`@ACTIVE` 亦可）；该入口头部与 `mode=foreground` 统一为「前台窗口」
- **`screenshot` 的 `filePath` 不展开环境变量**（`%TEMP%\x.png` 会生成名为 `%TEMP%` 的字面目录）→ 现在展开 `%VAR%`
- **`debug_terminate` 对运行中的目标进程报「已终止」却实际未杀**：`ICorDebugController::Terminate` 要求进程处于已停（synchronized）态，运行中直接调用会因未同步失败（此前被静默吞掉、误报成功）。现引擎在终止前先协作停（`Stop`）再终止；`debug_launch` 会话另用 OS 进程句柄兜底强杀；终止失败不再吞——如实返回「终止失败」。agent 仍是**一次** `debug_terminate` 调用，无需先停/先附加
- **`screenshot` 选中「前台无标题窗口」时备注自相矛盾**：此前固定写「它不在 `screenshot_windows` 清单里」，但 `screenshot_windows` 对**前台**窗口即使无标题也会以 `(无标题)` 列出；现按该窗是否实际入清单如实区分
- **超长窗口标题被静默截断且无任何提示**：`screenshot_windows` 与 `screenshot` 头部遇超长（>255 字符）标题时截到 255 却看不出被截断（看似"标题就这么长"，误判排查）→ 现截断处补 `…` 明示；仍**不返回完整超长标题**（对定位无价值、且会灌爆上下文）
- **非 100% 缩放下显示器/截图尺寸与坐标按「逻辑像素」上报**：进程 DPI 感知的上下文常量传错（`DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2` 官方定义为 `-4`，误写 `+4` → `SetProcessDpiAwarenessContext` 恒失败、进程停留 DPI-UNAWARE）。在 125%/150% 缩放下 `screenshot_displays`/`screenshot` 会把显示器与图像缩小上报（1920x1080 报成 1536x864、缩放报 100%），与「虚拟屏物理像素 / 原生 1:1」契约不符 → 现修正常量，坐标与尺寸恢复物理像素、缩放如实

## [2.1.0] - 2026-09-27

### Added

- **`ui_*` 工具新增可调超时 `timeoutSeconds`**：`ui_find`/`ui_action`/`ui_input`/`ui_get` 新增 `timeoutSeconds`（默认 5，1-300），`ui_wait` 的 `timeoutSeconds` 同时驱动单次 UIA 调用护栏。此前单次 UIA 调用固定 5s 护栏**不可调**，目标响应慢时 agent 只能看到「UIA 调用超过 5s 未响应」而无处加大超时，易误判为「环境 UIA 不可用」。超时提示现明确「这是单次调用护栏、不代表环境 UIA 不可用，可增大 timeoutSeconds 重试」

## [2.0.2] - 2026-09-27

### Fixed

- **`ui_*` 工具在「桌面顶层窗口枚举慢」的机器上全族超时失败**：窗口定位此前经 UIA 桌面根全量枚举（`FindAllChildren`），必须走完所有顶层窗口——当桌面存在响应慢的 shell 窗口（如 `Progman`/Program Manager）时会阻塞数秒，超过 5s 护栏后 `ui_find`/`ui_action`/`ui_input`/`ui_get`/`ui_wait` 一律报「UIA 调用超过 5s 未响应」。现改为在桌面取「首个匹配」（`FindFirstChild` 命中即返回），不再遍历整个桌面；匹配条件（`ControlType.Window` + 进程 + 标题）与「取首个匹配」的语义保持不变

## [2.0.1] - 2026-09-24

### Changed

- **MCP 握手简介恢复覆盖全部能力族（agent 可见行为变化）**：`ServerInstructions` 的「## 何时使用」此前只写反编译 / 动态调试两类，UI 自动化（`ui_*`）、一键复验（`debug_verify`）、现场改值（`debug_set`）、运行到目标（`debug_run_to`）等能力对 agent 不可发现；现补齐各能力族触发条件，简介句由「两类能力」改为静态分析 / 动态调试 / UI 自动化 / 视觉监视四族，并修正兜底前缀清单（补 `ui`/`screenshot` 及未带前缀的静态工具）

## [2.0.0] - 2026-09-22

### Added

- **`screenshot` 窗口/屏幕截图工具**：`mode=window`（按 `processId`/`windowTitle` 定位主窗口，窗口未出现自动等待）/ `screen`（全屏）/ `region`（按 screen 返回图像素裁局部）三模式，直接返回图片（供多态模型观察 UI 状态做自动化冒烟）；抓取链 **WGC 优先**（被遮挡/后台窗口照截，无需置顶、无需抢前台）→ PrintWindow → BitBlt 兜底，头部如实标注来源；`format` 默认 png、jpeg+quality 可压体积，单边超 2000px 自动等比缩放；base64 后 ≥2MB 或指定 `filePath` 自动改为**落盘返回绝对路径**（默认 `%LOCALAPPDATA%\DotNetDebuggerMcp\screenshots\`，不自动清理）。独立于调试会话，不要求 `debug_launch`/`debug_attach`

### Changed

- **平台基线升级为 Windows（破坏性）**：全链目标框架升至 `net10.0-windows10.0.22621.0`（WGC 的 WinRT 投影需要）——**NuGet 包自本版本起仅支持 Windows**（装到非 Windows 环境会无法运行）

## [1.9.1] - 2026-09-15

### Fixed

- **反编译/静态分析不再长期占用被分析程序集所在目录的 dll**：此前反编译工具（`decompile`/`decompile_member`/`decompile_to_dir`/`decompile_to_project` 及 Web 代码视图）解析引用程序集时，会给每个依赖程序集开文件句柄并持有到 GC 回收——期间在另一进程执行 `dotnet build`（`--no-incremental`/`clean`/首次复制）会因共享冲突报 `MSB3061`/`MSB3021`/`MSB3027`，点名占用进程为 DotNetDebuggerMcp；反编译返回后文件仍被占用 30 秒以上，需等 GC 或终止 MCP 才释放。现依赖程序集在解析时一次读入元数据并立即关闭句柄，工具返回后构建工具即可删除/替换这些 dll

## [1.9.0] - 2026-09-10

### Added

- **`debug_modules` 已加载模块工具**：列出当前调试会话已加载的模块（短名 + 磁盘路径）——确认目标程序集是否已加载（行/成员/源码行断点定位要求模块已加载），断点待绑定排障
- **`debug_terminate` 终止目标进程工具**：强制结束当前调试会话的目标进程（非正常退出）并关闭会话——调试/复验结束后收口。`debug_disconnect` 只断开调试、目标进程继续独立运行；本工具直接结束目标（launch/attach 会话均适用，可选 `exitCode`，默认 0）

### Changed

- **调试工具描述（`[Description]`）修正**：`debug_attach` 不再暗示「冻结在 Main 前」（改为「冻结在附加时刻的执行点」，`debug_state` 的 Attaching 措辞同步澄清 launch/attach 差异）；`debug_evaluate` 补注支持 `$exception` 伪根；`debug_breakpoint_set` 补注 token 方式的 `ilOffset` 须落在 IL 指令边界 + 同址重复设置会替换；`debug_stack` 补注 async 状态机帧可能读不到栈
- **`search_string` 新增 `includeCompilerGenerated` 参数**：默认仍跳过编译器生成类型；置 `true` 时连编译器生成类型（async 状态机 `<Go>d__N`、lambda 闭包等）一并扫描——async/lambda 方法里的字符串字面量位于其生成类型的方法体内，此前默认过滤会漏检（如 CoreMes `OnStartup`/`OnInitialized` 里的字面量扫描不到）。`.codegraph`/`list_types` 默认过滤语义不变

### Fixed

- **源行断点未命中时不再归咎单一随机模块**：`debug_breakpoint_set` 用 `sourcePath`+`line`（未指定 `moduleName`）扫描各已加载模块 PDB，若都没有该源文件，此前会把最后遍历到的某个模块的「PDB 中未找到源文件 X（模块 Y）」当成结论（CoreMes 实证：源文件明明在 CoreMes.dll，却提示 Wpf.Ui.Yin.dll，误导）。现聚合为「已扫描 N 个已加载模块（…）的 PDB 均未包含该源文件」，如实说明扫描范围
- **无效 IL 偏移设断点返回中文提示（原为裸 HRESULT）**：`debug_breakpoint_set` 用 token 定位时若 `ilOffset` 落在指令中段或越界，运行时拒绝（`CORDBG_E_UNABLE_TO_SET_BREAKPOINT`）——现转成中文提示，说明须落在 IL 指令边界/序列点，并给出方法 IL 长度，引导改用反编译视图行或方法入口。修复前 agent 看到的是英文裸 HRESULT
- **`debug_evaluate` 支持 `$exception` 伪根**：异常停点下可直接求值 `$exception._message`、`$exception.InnerException` 等（此前仅 `debug_variables`/`debug_object` 支持，evaluate 报「表达式子集不支持 `$`」）——表达式词法现允许 `$` 起始标识符（仅 `$exception` 伪根有值，其它 `$xxx` 报未知根）
- **`debug_run_to` 单步后立即调用被残留单步事件吞掉**：前序 `debug_step` 的停点事件尚未被事件缓冲消费时（缓冲滞后于引擎），run_to 会误判「停在 STEP_NORMAL，尚未到目标」并清掉临时断点。现 run_to 总是尝试 continue（引擎对「已在运行」的 continue 是安全空操作），并把 continue 前旧停点快照与残留 `StepCompleted` 一律按陈旧停点跳过、继续等到真正目标命中
- **同一地址重复设置断点不再导致单步卡死**：`debug_breakpoint_set` 对同一 `(模块, 方法 token, IL offset)` 再次设置时**替换**旧断点（最新 `hitCount`/`mode`/`condition` 生效），而非新增一个同址断点——多个 ICorDebug 断点落在同一地址会产生重复命中回调，且从该地址单步时因排队回调原地重命中（`debug_step` 看似无效）。修复后从断点处单步正常推进
- **`debug_variables`/`debug_evaluate` 实例方法参数名错位**：实例方法停点读变量时，`this` 占用首个形参名、其余形参整体右移、真实末参退化为 `slotN`（如 `UpdatePlcOnline(type, isOnline)` 显示 `type`=this、`isOnline`=type、`slot2`=isOnline；`OnStartup(e)` 显示 `e`=this、真参=`slot1`）。现按 ICorDebug 参数槽对齐：实例方法槽 0 命名为 `this`，形参名从槽 1 起套用——`debug_variables`/`debug_evaluate`/`debug_set` 的路径根名与按名白名单同步修正
- **`debug_object` 数组目标返回头与空结果文案**：数组目标的返回头由「对象」改为「数组」（与对象区分）；空对象/空数组的兜底文案去除与显示值重复的措辞（`对象/数组 {path}（depth=N）：{Display}（无 children）。`）

## [1.8.0] - 2026-09-10

### Added

- **`debug_verify` 一键复验工具（V1，调试-修复-复验闭环最后一跳）**：读场景 JSON 文件（`target` 启动快照 + 可选 `build` 重编译 + `steps` 断言序列）一条命令执行到 **PASS/FAIL**——agent 改完源码可自证修复。可选 `build` 分支先 `dotnet build` 重编译场景指定工程（**产物自动拿取**：build 成功后按项目默认输出路径定位，不设置 OutputPath、agent 不写路径/TFM；`target.commandLine` 写工程入口 exe 文件名+参数，首段文件名须与产物同名，build 失败绝不启动旧产物）；随后启动目标并逐步骤执行（`breakpoint` 成员级定位下断点 / `continue` 等停点 / `assert` 断言：`breakpointHit`（`breakpointIndex` 0-based 引场景内断点步骤）/`evaluate`（equals 精确或 contains 子串）/`output`（contains，out/err）/`state`/`noException`），**断言失败即停（fail-fast）**返回失败步骤+目标输出尾部；`ui`/`set` 步骤类型预留（依赖 U1/W1，运行时报「依赖未就绪」）。执行结果直接落 AgentActionLog；断言失败理由中的求值实际值同走 DB1 敏感脱敏。Engine/Session 零改动（宿主新增 `Services/VerifyScenario`+`VerifyBuildRunner`+`VerifyService`）
- **UI 自动化全 UIA 化（U1A，`ui_find` / `ui_action` / `ui_input` / `ui_get` / `ui_wait`）**：在 U1 连接/语义标注基础上把 UI 驱动 100% 收敛到 UIA 语义 pattern——新增语义动词 `ui_action`（verb=invoke/toggle/select/expand/collapse/focus/scroll/scrollintoview/windowstate，按控件能力分派 pattern 而非固定「点一下」）、写值 `ui_input`（Value→RangeValue→LegacyIAccessible；**写入后读回确认生效**，ValuePattern 静默 no-op 时自动退回 RangeValue，全部无效果则中文报「写入未生效」——跨 provider 稳定的假成功防护）、读值 `ui_get`（value/name/toggle/selected/expandstate/rangevalue/enabled/offscreen/rect/helptext）；`ui_find` 行格式把 `Invoke✓` 换成真实能力清单 `patterns=…`；`ui_wait` 改为事件化 + 200ms 轮询兜底。**不再有任何物理输入**：不移动真实光标、不注入鼠标/键盘、不抢前台（仅目标窗口最小化时经 WindowPattern 还原）；右键/双击等 UIA 无入口手势返回明确中文拒绝并引导改用等价菜单/命令的 `verb=invoke`。`ui_find` 仍对命中控件 Name/AutomationId 做**同名成员语义反查**（可 `decompile_member` 看实现）；真实操作全部写入 AgentActionLog；provider 因后台/不可见拒绝语义动作时错误文案附 `ui_get what=offscreen` 排查引导（不静默提前台）
- **`debug_variables` names 按名白名单读取（DB2）**：新增 `names` 参数——逗号分隔白名单（空=全量），精确忽略大小写匹配栈顶帧局部/参数**展示名**（含 PDB 局部名、元数据参数名、无符号名的 `slotN`，与异常停点的 `$exception` 伪变量）；同名跨作用域（locals/arguments 分节）都返回。**最多 50 项**，超限中文拒绝（防整帧当白名单）；白名单里未知名在返回尾段列出当前帧可用名（**零值反馈不静默**——不会再静默返回空而让 agent 误以为变量不存在）。头部注明白名单项数→命中数；命中对象照常逐字段走 DB1 敏感脱敏——大帧/敏感现场只读需要的变量，省 token 且缩小暴露面
- **`debug_object` 对象结构受控递归下钻（D1）**：进程停在断点/异常后，把已定位的对象/数组按 `depth` 层递归展开 children 树（默认 2，上限 6；每层字段/元素上限 `limit`，默认 32、范围 1-128，超限「共 N（前 M）」提示；**同路径环输出 `<cyclic>` 占位不再下钻**，长链/自引用对象不会死循环）。`path` 与 `debug_evaluate` 同款路径文法（根=栈顶帧局部/参数名 + 字段/下标，支持 `$exception` 伪根如 `$exception.InnerException`）；标量/字符串/null 终值返回中文「不是对象/数组」提示。分工：`debug_evaluate` 取标量值，`debug_object` 探索对象结构——先 `debug_variables` 见一级字段，再 `debug_object` 逐级/多级下钻，不盲猜路径
- **`debug_timeline` 新工具（V3 统一时间线）**：把目标进程日志（`log`，仅 launch 会话有）、调试事件（`bp`/`step`/`exc`/`skip`/`trc`/`state`/`engine`，含引擎日志）与 agent 动作（`act`）三源按时间合并成一条统一时间线——按 `[HH:mm:ss.fff] tag 内容` 逐行对齐复盘「先 A 日志 → 命中 B 断点 → agent 改值 → 再 C 异常」的完整因果链（三源各自保留内存环形缓冲：输出 2000 行 / 事件 500 条 / 动作 1000 条；同毫秒按源内序号稳定排序）。`lines` 取最近 N 条（默认 100）、`filter` 子串过滤（忽略大小写）、`kind` 按源筛选（all/log/act/bp/step/exc/skip/trc/state/engine）；头部报告三源总量与时间范围
- **`debug_set` 停点改值工具（W1 现场改写）**：进程停在断点/异常后，把局部变量/参数/对象字段/数组元素当场改成新值，返回「原值 → 新值」回显再 `debug_continue` 观察行为——「把 X 改成 Y 再跑看是否复现/消失」的二分定位闭环。`path` 与 `debug_evaluate` 同款路径文法（根=栈顶帧局部/参数名 + 字段/下标）；`value` 支持 `null`（引用置空）/ `true`/`false` / 数字（**无符号 `0x` 十六进制**，或**带符号十进制**整数/小数/科学计数，可带 `m/f/d` 后缀——按目标类型转换：浮点接受小数/后缀，整型拒后缀）/ 同帧另一条对象路径（引用重定向）。对象内 struct 字段、引用重定向均经 spike 实测支持；**enum 与 decimal 对象字段的整值直写 v1 均为中文降级提示**（字段终端是对象值非 GenericValue，spike/review 实测记录于 spec §7；decimal 需 func-eval/子字段间接写，v2 候选）。不做：改 readonly/const/静态字段（元数据前置拒绝）、构造新对象、字符串内容（双引号/单引号文本不在文法内，char 请用整数码点）。注意风险：写目标进程内存可能使其崩溃——工具说明与返回文案均明示，只写读链路可定位的目标；目标引用为 null 时重定向无类型校验须保证同型

### Breaking

- **UI 工具面改为语义动词（U1A）**：删除 `ui_invoke`（click/rightClick/doubleClick）与 `ui_scroll`（物理滚轮），新增 `ui_action`（语义动词）/`ui_input`（写值）/`ui_get`（读值）；`ui_find` 行内 `Invoke✓` 改为 `patterns=` 能力清单；`ui_wait` 改为事件化。**不再有任何物理输入**（不移动光标/不注入输入/不抢前台）；右键/双击 UIA 无入口，改用等价菜单/命令的 `ui_action verb=invoke`。旧 `ui_invoke`/`ui_scroll` 从未进入任何发布版本，无迁移负担。

### Changed

- **读值输出敏感脱敏（DB1）**：`debug_variables`/`debug_evaluate`/带变量轨迹（trace）的变量值对疑似凭据（api key/secret/password/token/credential/auth/连接串等，**按变量名归一化 exact-match** 或 **按值内容形态**——JWT/PEM/AWS/GitHub/Slack/Google/OpenAI/Stripe/npm/GitLab/Bearer/`Key=…` 连接串）自动脱敏为 `[已脱敏:疑似凭据]` 占位符，并在 `debug_variables` 头部计数提示 / `debug_evaluate` 行内单次提示「疑似凭据已脱敏——请用该出口提供的类型/长度/null 等非敏感信息判断，勿读原始值」。`debug_evaluate` 表达式级一并覆盖（表达式末段标识符敏感即脱敏，防「换个变量名读同一 secret」绕过）；null/平凡值（空/none/0/true…）不动——「为什么我的 token 是 null」仍可调。子串不误伤（`tokenCount`/`cookieCount` 照常可读）。停点 `message`（如异常 Message）同按内容形态脱敏（含 `Password=`/`Bearer` 等形态时给占位符，普通消息原样）；不脱敏目标自身控制台输出（`debug_output`）
- **`debug_state` 退出码与 attach 反馈（V3 顺手项）**：launch 会话进程已退出时状态行附 `（目标已退出：exitCode=N）`（退出码由进程退出事件捕获；attach 会话 ICorDebug 不提供退出码，提示「退出码不可得」）；attach 到长活目标且进程运行中时提示「已附加成功，进程继续独立运行（无停点不会自行停下），设断点后 debug_continue/debug_wait 等待命中」——不再看起来像卡住
- **`debug_processes` 子进程链标注 + 切换引导（D2）**：存在当前会话目标时，以 kernel32 Toolhelp 快照（pid→父 pid 全表）把目标的 .NET 子孙进程（子/孙/曾孙全链，多层深度）在行尾标注「← 会话目标(X) 的子进程/第N代孙进程（父 Y）」，返回尾部附引导「业务代码在子进程时需停当前会话（debug_disconnect/停断点）后 debug_attach &lt;childPid&gt; 单独调试」——帮 agent 找到 dotnet run/worker/testhost 类目标自起子进程里的业务代码。边界：**单活动会话**（不支持同时调试多进程，只发现+引导切换）；子进程自身输出不在 `debug_output` 捕获范围（launch 只捕获父进程 stdout/stderr）
- **`debug_set` 枚举文案口径对齐**：README 与工具描述由「枚举给底层整数值」改为如实口径「枚举仅底层 GenericValue 形态可写整数值，enum 对象字段 v1 降级」——与实测一致（enum 对象字段终端为对象值，v1 给中文降级提示）

### Fixed

- **`debug_processes` 只列实际探测到 CLR 的进程**：dbgshim `EnumerateCLRs` 对无 CLR 进程返回成功但枚举数为 0（源码语义），此前这类进程被误列为 `CLR <unknown>`，导致列表混入大量无关进程（如 svchost/conhost），本项修正为仅保留带真实 CLR 版本的行——列表更贴近「可附加的 .NET 进程」，D2 子进程链标注也基于此精确枚举
- **`debug_set` 回显值同受敏感脱敏（DB1 出口补齐）**：改写敏感路径（如 `b.Password`/`cfg.Token`）时，「原值 → 新值」回显中的**原值与新值**同样按表达式级敏感名（末段标识符归一化匹配）+ 值内容形态判定脱敏为 `[已脱敏:疑似凭据]` 占位符并附提示——不再因回显旧值而泄露凭据；非敏感路径（如 `b.A`）输出不变

## [1.7.0] - 2026-09-08

### Added

- **`decompile_il` 新工具**：按方法 token（0x06 开头，signature 行尾取）返回该方法体的 IL 反汇编文本——async 状态机等无业务源码可看时直接看真实 IL（含结构化 try/catch 块），与 `decompile_member` 的 C# 还原互补
- **`debug_run_to` 新工具**（对标 VS「运行到光标」）：让进程运行到目标位置后自动停下——`typeName`+`line`（反编译视图行）或 `typeName`+`memberName` 任一定位即可；内部设一次性断点→自动继续→命中即停且临时断点自动移除（超时/命中其它断点/进程退出也都自动清理，不留残留）；调试 async 业务「让程序跑到某行停一下」无需理解状态机内部
- **`debug_breakpoint_set` 成员级定位**：`typeName`+`memberName` 直接对方法设断点（单匹配直设；重载/同名多匹配返回 `#MEMBER` 清单用 `methodToken` 精确重设；属性/事件/字段成员给中文提示）——不再需要先反编译拿 token 再设的两跳

### Changed

- **`debug_launch` 默认工作目录**：`workingDirectory` 空时默认 = **目标 exe 所在目录**（原为继承 MCP server 当前目录）——对齐手动启动 exe，目标产物写到自己目录、不污染 server 环境；launch 返回会报告实际生效工作目录；Web 应用等需显式传 bin/publish 目录的场景不受影响（可传参覆盖）
- **`debug_launch` 返回不再附「当前状态：」瞬时快照**：改为固定说明「进程已冻结在 Main 前」（原返回在事件缓冲未追上时可能出现误导性的 `None`）；实时状态经 `debug_state` 查询

### Improved

- **`debug_stack` 帧名真名化**：每帧显示 `类型.方法 [token]`（如 `DebugTarget.Program.Work [0x06000005]`）取代裸 `模块!0x…`；token 保留在行尾供下断点闭环。嵌套类型名用 `+` 连接（`Ns.Outer+Inner`，可直接作 `typeName` 定位）
- **async 状态机调试引导**：`debug_step` 停在编译器生成的 async 状态机帧（`<X>d__N.MoveNext`）时，返回提示改用行断点；`debug_wait`/`debug_state` 停点上下文遇状态机帧显示「编译器生成 async 状态机（对应 async 方法 X）」备注并建议用行断点断还原源码的 await 行——agent 不再迷失在无源码的 MoveNext 机器码里

## [1.6.0] - 2026-09-07

### Added

- **条件断点（P7）**：`debug_breakpoint_set` 新增 `condition` 参数（P6 表达式子集，如 `i == 3`、`order.Customer.Id == 42`）——条件为真才停/记，循环中「第 N 轮才出错」的场景不再逐轮 continue 或全量 trace。条件求值纯读无副作用、在引擎命中瞬间完成（false 放行对目标不可见）；`Hits` 计条件为真次数（`hitCount` 组合=「第 N 次条件为真起停/记」）；条件语法错在设断点时当场拒绝；命中时求值失败（变量不可见/缺字段/非布尔）放行并在 `debug_state`/`debug_wait` 反馈「条件未通过 N 次（最后错误：…）」——防「条件写错永不命中」静默空等
- **表达式求值 `debug_evaluate` 新工具（P6）**：进程停在断点/异常时求值表达式的当前值（纯读、无副作用，不执行目标进程代码）。支持成员访问（`order.Customer.Name`）、数组/字符串**任意下标**（`list._items[50]`——引擎按路径逐段直读，不受变量树一级 32 子项截断限制）、一元 `!` 与单次比较（`== != < <= > >=`；数值/字符串/布尔同类比较，True/False 直接判定）、字面量（int/string/true/false/null）。属性不可直接读（getter 是目标代码），自动按字段约定降级（`X→_x→_X→<X>k__BackingField`），未命中报错附可用字段清单；未知根名报错附可用变量清单。不支持算术、方法调用、赋值、链式比较、括号
- **launch 蹲守 CLR 启动（P9）**：`debug_launch` 用 `RegisterForRuntimeStartup` 蹲守目标 CLR 启动（回调时机=Main 执行前）后立即附加，替换旧「固定等 1 秒延迟窗口」——**任意 .NET 程序无需自带启动延迟即可从第一行业务代码前调试**（launch 返回时进程冻结在 Main 前，从容设断点后 `debug_continue`）；目标进程 CLR 启动超时/提前退出给出可诊断提示
- **进程发现（P8）**：新增 `debug_processes` 工具——列出本机可附加的 .NET 进程（pid/进程名/CLR 版本，dbgshim `EnumerateCLRs` 权威探测，调试器自身排除，`filter` 进程名子串过滤），agent 自主定位目标 pid 后 `debug_attach` 附加
- **断点命中计数 + trace 模式（P5）**：`debug_breakpoint_set` 新增 `hitCount`（第 N 次命中起每次都停/记录，默认 1）与 `mode`（`stop`=命中停默认 / `trace`=命中不停、快照栈顶帧变量后自动继续）。trace 轨迹环形上限 100 条，`debug_wait`/`debug_state` 批量消费式取回（一次调用拿回整批循环命中，token 数量级节省）、`debug_breakpoint_list` 显示模式/命中计数/未读轨迹数；两者可正交组合（第 N 次起开始记录）
- **停点上下文（P4）**：`debug_wait`/`debug_state` 新增 `contextLines` 参数（默认 100，0=不附）——停点时附反编译视图当前语句周边代码（行号=decompile 输出行号，可直接用于 `debug_breakpoint_set(typeName, line)`）；方法完整行数 ≤ 预算显示整个函数，超出按当前语句截取并注明，当前语句标 `← 当前语句`
- **行断点（P3）**：`debug_breakpoint_set` 新增两种定位方式——`typeName`+`line`（反编译视图行：agent 看到反编译输出第 N 行可直接在该行下断点，与 decompile 输出行号同系）与 `sourcePath`+`line`（PDB 源码行：按异常堆栈/日志里的源文件+行号直接断案发现场，支持绝对/相对/仅文件名）。两种方式 moduleName 可省（跨已加载模块解析，多模块命中提示消歧）；行落在无独立语句处（大括号/签名行）自动落方法首条语句并在返回中注明
- **源行断点延迟登记（R6）**：`debug_breakpoint_set` 的 `sourcePath`+`line` 方式不再要求模块已加载——模块未加载/已加载模块未命中时登记延迟项并返回「断点已登记」，目标模块加载后自动按 PDB 解析「源行 → 方法+IL」并绑定（`debug_launch` 冻结在 Main 前即可直接设源行断点，agent 无需感知模块加载时机）；`debug_breakpoint_list` 对未解析的源行断点展示「待解析绑定」。`typeName`+`line`（反编译视图行）仍要求模块已加载（反编译行本质绑定模块视图）
- **异常现场增强（P2）**：`debug_variables` 异常停点新增 `$exception` 节（当前异常对象：类型全名/Message/一级字段展开）；`debug_state`/`debug_wait` 停点现场附异常 Message
- **`debug_exceptions` 类型过滤生效**：`typeName` 空 = 全部异常；否则异常类型全名与 typeName 相等或以「.typeName」结尾（短名如 `DivideByZeroException`，忽略大小写）才停；不匹配的异常跳过不停，`debug_wait`/`debug_state` 附「期间跳过 N 个不在过滤范围的异常」反馈（防类型名写错静默空等）
- **`debug_output` 新工具（目标进程输出转发，R8 增强）**：查看被调试进程的控制台输出（stdout/stderr，旧→新，每行带 `HH:mm:ss.fff` 时间戳便于与断点/异常命中对时，`lines` 默认 50，`filter` 只返回含关键字的行）；`debug_launch` 启动的会话自动捕获目标输出（环形缓冲最近 2000 行，进程运行中可随时拉取，attach 附加的会话不捕获）。agent 调试时可直接看到目标自己的日志/异常打印/退出码
- **`debug_wait` 附带目标输出**：新增 `outputLines` 参数（默认 20，0=不附），停点/退出/超时三种返回都附目标最近控制台输出，免额外调用；高频日志下可用 `outputFilter` 只保留含关键字的行
- README 新增「第三方组件」一节：列出直接依赖的上游开源项目及其许可证

### Changed

- **`decompile`（类型级）输出渲染统一**：与行映射/Web 代码视图切换为同款渲染管线（探针实测与旧行为存在行数与行内容差异）——从此 `decompile` 输出行号 = 行断点坐标 = Web 视图行号三方一致；表现为输出不再以 `using` 指令开头、成员间空行略有变化，代码内容不变
- `debug_exceptions` 行为变化：此前设了过滤器即停**全部** first-chance 异常（typeName 不生效）；现按上述语义过滤，且同一异常的后续传播阶段（USER_FIRST_CHANCE/CATCH_HANDLER_FOUND）不再重复停

### Fixed

- **launch 后立即设行断点在慢机器上可能失败（CI 实录）**：attach 完成与目标模块（入口程序集）加载完成存在竞速窗口——模块登记快照若跑在加载完成之前，该模块既不在登记表也不会再收到 LoadModule 回调（登记表永久缺模块），行断点报「在已加载模块中未找到类型…（已扫描：System.Private.CoreLib.dll）」、token 断点停留待绑定不命中。引擎现于**首次 continue 前重扫已加载模块并补绑**（进程仍冻结=完备快照，可赶上 Main 入口类断点）；行断点定位失败的报错附「先 debug_continue 再设行断点」指引

## [1.5.0] - 2026-09-06

### Added

- **Web 调试展示面（`--web`，P4）**：宿主新增 `--web` 启动 Blazor Server 网页（内嵌 Kestrel，`--web-port` 指定端口，缺省自动选空闲端口并拉起默认浏览器）。页面提供反编译代码视图（Monaco 编辑器，语法高亮 + 断点/当前执行行装饰 + 随明暗主题切换）+ 动态调试面板（调用栈/局部变量/线程，BB 组件）+ 最小控制（启动并附加/断点/继续/单步/断开），与 MCP agent 共享同一调试会话（agent 经 `debug_*` 工具调试时浏览器可实时观看）；默认暗色 Fluent 主题。反编译 IL→行映射基于 ICSharpCode.Decompiler 序列点（无 PDB 亦可语句级定位）
- **`web_open` 按需开启 Web 监视器（行为变化）**：新增 `dotnetdebugger_web_open` 工具——agent 按需打开 Web 调试监视器，**幂等**（进程内只起一个 Kestrel，重复调用返回同一地址，不重复拉起浏览器）；缺省端口 0 = 自动选空闲端口，可传 `port` 指定。MCP server **默认不再开启 Web**：`--web` 保留为启动时手动开启，与 `web_open` 收敛同一幂等启动入口（混用不重复启动）——此前配置 `--web` 常驻的客户端可去掉该参数，改为 agent 会话中按需调用
- **动态调试 MCP 工具面（P3）**：新增 `dotnetdebugger_debug_*` 系列工具——会话（`debug_launch`/`debug_attach`/`debug_disconnect`/`debug_state`）、控制（`debug_continue`/`debug_step` into/over/out、`debug_wait` 等待停点直接返回停点现场，免轮询）、断点（`debug_breakpoint_set`/`_remove`/`_clear`/`_list`，按 模块+方法 token+IL offset；模块未加载时登记待绑定、加载后自动绑定）、观察（`debug_stack`/`debug_threads`/`debug_variables`）、异常断点（`debug_exceptions`/`_clear`）。控制工具**异步返回（带默认超时）**，停点信息经查询工具或 `debug_wait` 获取。新增 `DotNetDebugger.Session` 库（会话管理 + 停点事件缓冲 + agent 轨迹日志）
- **动态调试引擎 v1（`DotNetDebugger.Engine` 库）**：进程内 .NET 调试引擎（ICorDebug 通道，ClrDebug + DbgShim），支持启动/附加目标进程、按方法 token+IL offset 下断点、continue、单步（PDB 序列点语句级；无 PDB 退化为单条 IL 指令步进）、读线程/调用栈/局部变量（对象/数组一级展开 children）、first-chance 异常断点、统一 `DebugEvent` 事件流；宿主另有 `-dbg` CLI 一次性调试命令
- **测试设施**：`tests/TestData` 追加可执行调试目标 `DebugTarget.exe`；新增 `DotNetDebugger.Engine.Tests`（真实子进程 attach/断点/单步/状态/异常）与 `DotNetDebugger.Session.Tests`（会话管理/轨迹）集成测试，串行执行避免 ICorDebug 会话干扰

### Fixed

- **断点命中匹配补充模块校验**：命中事件此前仅按 方法 token+IL offset 匹配登记断点，不同模块撞 token 时会误判命中；现按 模块+token+offset 匹配（运行时模块名不可得时退化为旧行为）。顺带修正「方法无 IL 代码」报错文案（不再误导为「可能未 JIT」）

### 重构

- **仓库/包改名：ILSpyMcp → DotNetDebuggerMcp**：NuGet 包 id / CLI 命令 `ilspymcp` → `DotNetDebuggerMcp`；MCP 服务器注册名建议 `dotnetdebugger`（工具前缀 `dotnetdebugger_*`）；解决方案拆为五项目（`DotNetDebugger.Decompiler` 反编译能力库 + `DotNetDebugger.Engine/Session/Web` 预留库 + `DotNetDebuggerMcp` 宿主 exe）。**行为不变**：16 个反编译工具名/参数/输出格式、CLI 参数与握手简介均保持（简介文字已更新产品定位）
- **反编译/静态分析能力抽为 `DotNetDebugger.Decompiler` 库**：`Metadata`（纯元数据组件）+ `InProcessDecompiler` + 自建 `DecompilerConfig`/`DecompilerText` 常量；宿主 exe 引用该库。对外行为零变化
- **包安装/更新命令变更（破坏性）**：`dotnet tool install --global ilspymcp` → `dotnet tool install --global DotNetDebuggerMcp`；旧 `ilspymcp` 包不再更新（新包从 1.5.0 起独立发版）

### 文档

- **README 增加 opencode v2 接入配置**：「接入 opencode」分 v2 / v1 两小节——v2 服务器名称位于 `mcp.servers` 下（附 `opencode.jsonc` 示例），v1 写法保留并注明 v2 仍兼容；工具名前缀说明对齐 v2 的 `<服务器名>_<工具名>` 组合规则；同时修正已过时的「握手注入工作目录」描述（1.4.0 起不再注入，相对路径以 opencode 会话工作目录解析）

## [1.4.0] - 2026-08-28

### Added

- **MCP 握手注入 Markdown 功能简介（行为变化）**：`ServerInstructions` 全面 Markdown 化——「## 服务器简介」（含触发条件：反编译/分析 .NET 程序集时使用）、「## 工具一览」（全部 16 个工具的简短用途索引，agent 握手期即可见全量工具清单，无需按需搜索）、「## 使用约定」（相对路径与 `lines` 分页）；更新检查报告并入「## 更新状态」段（自带标题），无新版本时仅状态行、无检查记录时整段不注入。工作目录行不再注入（客户端系统环境已提供）。opencode 2 等客户端握手期只注入 `ServerInstructions` 且工具目录仅部分常驻，此前 agent 对 ilspy 服务器能力与触发时机一无所知；简介刻意保持简短以防上下文截断，**新增工具必须同步 `AppText.HandshakeFeatureIntro` 的工具一览**

### 依赖更新

- `ModelContextProtocol` 2.1.0 → 2.2.0（上游为小版本更新：HTTP 扩展包新增混合会话模式与 header 解码边界修复，stdio 场景行为无变化）

## [1.3.2] - 2026-08-26

### Fixed

- **并发请求挂死修复**：MCP 模式下 `Host.CreateApplicationBuilder` 默认注册的 Console 日志写 stdout，与 JSON-RPC 响应共用同一条管道且互不协调；多个请求并发时日志行与响应字节交错可能撕坏响应帧，客户端永远等不到对应 id 的结果（表现为调用长时间无返回，12 路并发下必现）。现启动时清除默认日志提供者并把全部日志显式路由到 stderr（`ClearProviders` + `LogToStandardErrorThreshold = Trace`），stdout 只承载协议消息——与「日志必须走 stderr」的既有输出约定对齐

## [1.3.1] - 2026-08-25

### Changed

- **缓存固定 30 分钟滑动过期 + 5 分钟定时清理（行为变化）**：`DecompileCache` 原为仅容量 LRU（64 MB 满时驱逐），MCP 以 daemon 常驻时空闲仍占满内存；现固定 30 分钟滑动过期（`Get` 命中刷新过期时间，`Put` 顺带清理过期条目）+ 5 分钟后台定时扫描清理过期条目，常驻空闲后内存自动回落；容量 LRU 与指纹失效保持不变
- **`hierarchy` 空段占位（行为变化）**：基类链/接口/继承实现者三段中空段由「整段省略」改为输出 `（无）` 占位，与 `dependencies`/`call_graph`/`interface_usage` 等同族工具一致——此前 agent 无法区分「确实没有」与「输出不完整」，且容易按同族工具占位惯例类比推断而误判
- **`interface_usage` 非接口校验（行为变化）**：`typeName` 定位到非接口类型时返回中文提示（「X 不是接口类型，interface_usage 仅适用于接口；查类的继承/后代请用 hierarchy」），不再对普通类输出貌似有效的三段伪结果，避免 agent 误以为该类型是接口
- **工具描述修正（行为无变化）**：`decompile_member` 无匹配提示改为「未找到；存在相近成员名时附相近列表」（此前措辞暗示总有相近名）；`call_chain` 区分两处 `#MEMBER` 清单触发条件——起始方法名多匹配返回清单是「定位步骤（不反编译）」，被调内部成员超过 20 个才仅返回其签名清单；`decompile_member` 的 `typeToken` 说明优先级（提供时按 typeToken 定位、忽略 typeName）；`decompile_to_dir` 注明文件名规则（`{TypeName}.decompiled.cs`，嵌套类型保留 `+` 分隔）；`list_types` 措辞「显示类」改为「闭包/显示类」

## [1.3.0] - 2026-08-17

### Added

- `list_types` 新增 `namespaceContains` 命名空间子串过滤参数（忽略大小写，默认空=不过滤），嵌套类型按其最外层声明类型的命名空间归属；可与 `nameContains` 组合使用，按命名空间定位类型免分页扫全量；CLI 同步提供 `-ns|--namespacecontains` 选项（配合 `-l`）
- `decompile_member` 新增 `typeToken` 参数（CLI `-tt`）：`typeName` 存在歧义（命名空间与嵌套分隔的多种解释均命中同一名字）时返回歧义提示并列出候选类型（附类型定义 token `0x02` 开头），可用 `typeToken` 精确定位类型后再按 `memberName` 搜索成员；提供 `typeToken` 时 `typeName` 可不填
- 新增 `search_string` 工具（CLI `-ss|--searchstring`）：按字符串字面量子串（忽略大小写）在方法体 `ldstr` 指令中反查成员，输出每行 `类型全名::成员签名` + 转义后的字符串值 + 成员 token（可直接用于 `decompile_member` 的 `token` 参数反编译对应成员）；`typeName` 非空时仅在指定类型内反查，省略时跨程序集全部类型；适用于按业务文案/SQL 片段/配置 Key 反查代码位置，无需反编译全文
- 新增 `field_access` 工具（CLI `-fa|--fieldaccess` + `-fn|--fieldname`）：追踪指定字段的读取/写入/取地址位置——按 `fieldToken`（`0x04` 开头字段 token，取 `signature` 行尾或 `#MEMBER` 分隔行的 token）或 `typeName`+`fieldName`（忽略大小写，省略 `typeName` 时跨程序集搜索）定位字段后，反向扫描全部类型方法体的字段访问指令（`ldfld`/`ldsfld` 读取、`stfld`/`stsfld` 写入、`ldflda`/`ldsflda` 取地址），输出三段 `类型全名::成员签名` 来源成员（空段 `（无）` 占位）；字段名匹配多个字段时返回 `#MEMBER` 签名清单，用其中 token 作 `fieldToken` 精确定位；适用于追踪字段读写点、判断字段是否仍被使用
- 新增 `call_chain` 工具（CLI `-cc|--callchain`）：输出起始方法的方法级正向调用序列 + 被调用成员反编译组合视图——按 `token`（`0x06` 开头方法 token）或 `typeName`+`memberName`（忽略大小写，匹配多个方法时返回 `#MEMBER` 签名清单，用其中 token 精确定位）定位起始方法，扫描其方法体调用指令按 IL 序列出调用序列（每行 `序号. 类型::成员()` + 内部成员 token，token 可直接用于 `decompile_member` 反编译）；`includeExternal=true` 时保留跨程序集外部调用行（格式 `全名::成员名 [程序集名]`，默认 `false` 过滤）；对去重后的唯一内部成员（最多 20 个）逐条反编译，各成员体前有 `#MEMBER` JSON 分隔行（含 name/token/type），超过 20 个时仅返回 `#MEMBER` 签名清单；适用于追踪单个方法直接调用了哪些方法及其实现体
- 新增 `interface_usage` 工具（CLI `-iu|--interfaceusage`，`-i` 传入 includeIndirect）：接口使用情况组合视图——程序集内实现该接口的类型（`includeIndirect=true` 时含全部间接实现者，如接口的子接口、实现者及其子类，默认 `false`）、方法体调用接口成员的调用点（每行 `类型全名::成员名 → 接口成员名`，反扫全部非编译器生成类型方法体调用指令，内部接口 MethodDef 直判、跨程序集外部接口 MemberRef 沿 parent TypeRef 全名判定，含泛型实例化 MethodSpec 解包）与成员签名引用该接口的类型（签名级引用，与调用点互补）；三段空段输出 `（无）` 占位，元数据秒回；适用于回答「哪些类型实现了这个接口、程序集内哪里调用了它的成员」的接口使用全景
- 新增 `generic_instantiations` 工具（CLI `-gi|--genericinstantiations`）：泛型实例化使用点组合视图——输出指定泛型类型在程序集内被具体实例化的位置两段：成员签名中的泛型实例化（扫描全部非编译器生成类型的字段/方法/属性/事件签名，凡签名用具体类型参数实例化该泛型类型时输出 `类型全名::成员签名 → GenericType<arg, arg>` 行，如 `ILSpyMcp.Samples.GenericUser::public GenericBox<int> BoxInt; → ILSpyMcp.Samples.GenericBox<int>`，int/string 等不同具体参数各一行）与方法体调用中的泛型实例化（扫描全部类型方法体调用指令，凡调用该泛型类型的泛型方法输出 `来源类型::来源方法签名 → Echo<int>` 行、经成员引用实例化该泛型类型如 `new GenericBox<int>()` 时输出对应行）；两段空段输出 `（无）` 占位，元数据秒回；`typeName` 兼容带 arity 全名（`GenericBox`1`）与省略 arity/短名（`GenericBox`）两种输入；适用于回答「这个泛型类型在程序集内哪里被用什么具体类型参数实例化了」

### Changed

- **输出可靠性标注（行为变化）**：反编译输出含 `//IL_` 未解析注释时，头部提示由定性描述改为计数（「提示: 输出含 N 处 //IL_ 未解析注释（动态类型/异常路径），仅供结构参考」）；`call_graph` 方法体 IL 解码降级（部分方法体因 IL 损坏中止解码）时头部追加「提示: 本结果含 N 处降级解析（部分方法体 IL 未完全解码，仅供结构参考）」（仅新鲜扫描显示，命中缓存不标注），agent 可感知结果的解码完整性
- **`call_chain` 跨程序集调用链展开（行为变化）**：`includeExternal=true` 时，跨程序集外部调用行保留并展开——可解析的外部调用（主 dll 同目录/CWD/NuGet 缓存/共享框架/GAC，经 UniversalAssemblyResolver 定位磁盘程序集）在外部调用行后缩进输出 `程序集::类型::成员 调用:` + 被调方法体子序列（子序列内跨程序集调用递归展开、防环），解析失败的框架/外部调用在行尾标注 `（未找到程序集 X，视为框架/外部调用未展开）`；纯元数据读取，不加载外部程序集
- **全部工具描述精简（行为无变化）**：MCP 工具与参数的 `[Description]` 全面压缩并删除实现细节（IL 指令名、UniversalAssemblyResolver/MethodDef/MemberRef 等内部机制、`#MEMBER` 精确 JSON 格式），统一为「做什么 → 定位参数与默认 → 输出要点」三段式；重复的参数描述（`assembly`/`lines`/`timeoutSeconds`/`includeExternal`/`includeIndirect` 及分页页脚）抽为共享模板常量（`Configuration/ToolParameterText.cs`）一处维护；README 工具表与参数表同步重写

### Fixed

- **类型名歧义提示按工具给出解法（行为变化）**：`typeName` 存在歧义时，`decompile_member` 提示用 `typeToken` 精确定位、`field_access` 提示用 `fieldToken` 精确定位；`search_string`/`interface_usage`/`generic_instantiations` 无 token 参数，提示改为「该类型名在归一化后存在同名类型，请换用不含歧义的完整类型名」
- `call_chain` 跨程序集调用展开增加深度与节点上限（默认 5 层 / 200 节点）：超限的外部调用子树不再展开（按未展开处理），防 BCL 密集方法体在 `includeExternal=true` 时展开数百节点拖慢查询
- `generic_instantiations` 修复类型参数过滤漏洞：泛型方法内以类型参数调用（如 `Echo<T>`）不再产出虚假 `Echo<T0>` 命中；嵌套部分具体化实参（如 `GenericBox<SomeGeneric<T>>`）不再被误判为具体化实例化
- `cache_stats` 修复新工具来源名显示：缓存条目来源工具名映射此前缺 `search_string`/`field_access`/`call_chain`/`interface_usage`/`generic_instantiations` 五个新工具前缀，明细中会显示原始签名前缀而非工具名；现已补录（映射与各工具签名生成同源引用 `CacheSignatures` 常量，后续改前缀不再失同步）

## [1.2.3] - 2026-08-14

### Added

- `list_types` 新增 `nameContains` 名称子串过滤参数（忽略大小写，默认空=不过滤），大型程序集按名定位类型；CLI 同步提供 `-nc|--namecontains` 选项（配合 `-l`）
- `hierarchy` 新增 `includeIndirect` 参数（默认 `false`）：为 true 时一次返回接口/基类的全部间接后代（如接口的所有实现者及其子类、基类的所有子孙），免 agent 递归多次调用
- `dependencies`/`call_graph` 新增 `includeExternal` 参数（默认 `false`，CLI `-x`）：同时输出跨程序集外部类型引用（格式 `全名 [程序集名]`，如 `System.Console [System.Console]`），真实依赖链可见；CLI `-hc` 同步提供 `-i|--indirect` 选项传入 hierarchy 的 includeIndirect
- `decompile_to_dir` 的 `typeName` 支持逗号分隔多个类型批量写盘（默认空=全量）：一次调用写入多个指定类型的源码文件（每个类型一个 `{TypeName}.decompiled.cs`），如 `"A.B.C1,A.B.C2"`；找到的类型写盘、未找到的类型在结果中提示（附「未找到：」清单），部分成功也算成功；CLI 写盘（`-o` + `-t`）同步支持
- 新增 `assembly_info` 工具：输出程序集概览（程序集名与版本、目标框架、引用的程序集清单、实体类型计数（class/interface/struct/delegate/enum，过滤编译器生成类型）与入口点），元数据秒回，适合作为接触陌生程序集的第一站；CLI 同步提供 `-ai|--assembly-info` 选项
- `call_graph` 新增 `token` 参数（CLI `-tk`）：按方法 token 反向定位程序集内哪些方法体调用了这个具体方法（方法级调用点），输出 `类型全名::成员签名` 调用点行（含泛型实例化调用解包、编译器生成类型过滤）；token 取 `signature` 行尾或 `#MEMBER` 分隔行的 token，提供时 `typeName` 可不填、`includeExternal` 忽略
- 新增 `cache_stats` 工具（无参数）：输出进程内共享缓存状态——当前占用/上限（据此判断缓存大小设置是否合适）、条目数、命中率（会话启动以来的累计命中/未命中）与逐条目占用明细（按占用降序，含来源工具、参数与程序集），定位缓存大头；明细支持 `lines` 分页

### Changed

- MCP 握手注入 server 当前工作目录：agent 可据此解析 assembly/outputDir 相对路径，消除路径基准盲区
- MCP 握手更新提示改为指令式：检测到 ilspymcp 有新版本时，注入文本明确指示 agent 在会话开始的第一条回复中主动告知用户并提供升级命令（仅新版本时主动转述；已是最新时仍为背景状态行，不打扰用户）。CLI `-c/--check` 输出保持朴素状态行不变
- 反编译与元数据工具结果命中缓存时，头部信息块在「目标」行后追加「缓存: 命中（重复查询成本低）」行，agent 可感知重复查询低成本、放心多问；未命中或写盘工具（结果已在磁盘）不标注
- **元数据工具结果纳入全局共享缓存（行为变化）**：`list_types`/`signature`/`hierarchy`/`dependencies`/`call_graph`/`assembly_info` 此前每次调用都重新读取元数据，现与反编译工具共用同一内存缓存（按「程序集 + 参数」区分，程序集更新后自动失效），重复查询命中缓存并在头部标注「缓存: 命中」；写盘工具 `decompile_to_dir`/`decompile_to_project` 不缓存（结果已落盘）
- 各工具未找到类型时附相近类型名提示（行为变化）：decompile/signature/hierarchy/dependencies/call_graph/decompile_to_dir/decompile_member 在类型未找到时返回「未找到类型 X。相近类型：A、B、C」（相近类型为全名，可直接复制定位），agent 免自行猜测拼写
- `decompile`/`decompile_member` 描述点明入口粒度：`decompile` 为类型级入口（整类型源码）、`decompile_member` 为成员级入口（单个或多个成员实现体），消除「按成员反编译该用哪个工具」的歧义，无行为变化
- **`decompile_member` 多成员分隔行与超限签名清单改为 `#MEMBER` JSON 结构化行（破坏性变更）**：分隔行由 `=== 名字 (token) ===` 改为 `#MEMBER {"name":"...","token":"0x..."}`（跨程序集搜索时另带 `type` 字段标注成员所属类型），超限签名清单由每行 `签名  [token]` 改为 `#MEMBER {"name","token","signature","type"}`——agent 免解析文本分隔线，直接按行首 `#MEMBER ` 识别并解析 JSON 取 token（token 仍可直接用于 `token` 参数反编译）；`token` 单成员反编译输出不变
- **`decompile_member` 的 `typeName` 变为可选（行为变化）**：省略 `typeName` 时跨程序集按成员名搜索全部类型的成员（默认仍排除属性/事件访问器），头部目标描述相应改为「成员 Y（跨程序集，N 个匹配）」
- `decompile_member` 按名搜索范围扩展为字段/方法/属性/事件（行为变化）：此前 `memberName` 只命中方法，现字段、属性、事件同样按名子串匹配（属性/事件访问器仍默认排除）
- `signature` 工具每行行尾附成员 token（如 `public void Do(int);  0x06000505`，可直接用于 `decompile_member` 的 `token` 参数反编译对应成员），API 地图与成员反编译闭环
- `decompile_to_dir` 成功提示列出实际写盘的文件名（如 `已写入 2 个文件至 <dir>：A.decompiled.cs、B.decompiled.cs（来源 <assembly>）`），agent 免推导即可直接读取产物；文件名过多时列前 3 个 + 等 N 个
- 内部重构：统一工具执行样板（RunMetadataPe/RunToDisk/SectionBuilder）、拆分 decompile_member 与 call_graph 方法，并将 decompile_member 超限签名清单纳入共享缓存（重复查询命中时头部标注「缓存: 命中」）

### Removed

- **`decompile_to_dir` 移除 `nestedDirectories` 参数（破坏性变更）**：该工具恒为单文件写盘，参数此前即不产生效果；按命名空间嵌套目录输出请改用 `decompile_to_project`

## [1.2.2] - 2026-08-12

### Added

- `decompile_member` 新增 `token` 参数：按元数据 token 直接反编译单个成员（匹配超限清单与多成员分隔行中的 token 可直接用于反编译，闭环使用）
- `typeName` 参数兼容 `list_types` 行首类别前缀（如 `class Foo.Bar` 可直接复制使用，无需手动去掉前缀）

## [1.2.1] - 2026-08-12

### Changed

- 反编译引擎升级至 v11 正式版（ICSharpCode.Decompiler 11.0.0.9375）：修复 reference assembly 反编译崩溃、项目导出遇成员失败时中止等若干反编译问题，输出更稳定

## [1.2.0] - 2026-08-12

### Added

- 新增 `call_graph` 工具：扫描指定类型全部方法体 IL 的调用指令（call/callvirt/newobj/ldftn/ldvirtftn 等），输出被调用的程序集内部类型，以及程序集内方法体调用了它的类型（反向）。与 `dependencies` 的签名级引用互补，反映执行流中的实际调用；跨程序集类型与编译器生成类型（闭包/状态机）自动过滤。元数据秒回，支持 `lines` 分页；CLI 对应新增 `-cg` 选项

### Changed

- **不再依赖 ilspycmd（破坏性变更）**：反编译改为进程内 [ICSharpCode.Decompiler](https://github.com/icsharpcode/ilspy)（内置版本 11.0.0.9335-rc，随 NuGet 包分发），安装 ilspymcp 后开箱即用，无需再全局安装 `ilspycmd`
- **`timeoutSeconds` 语义变为「放弃等待」（破坏性变更）**：超时/取消返回提示文本且结果不入缓存，可调大 `timeoutSeconds` 后重试；进程内无法强杀，后台反编译任务经协作式取消中断
- **标准输出截断从行数改为数据量**：默认返回前约 8 KB、`lines` 参数单次最多约 32 KB（`lines="start-end"` 行号分页不变）；头部「当前输出」增加返回量 KB 与截断原因，并新增「剩余」行告知剩余数据量与「可一次获取/需分次获取」的建议 `lines` 范围
- 握手报告（CLI `-c/--check` 与 MCP 握手注入）不再报告 ilspycmd 安装/版本，改为仅报告 ilspymcp 更新状态（无有效检查记录时不注入）
- `decompile_to_dir` 的 `nestedDirectories` 参数当前不产生效果（写盘为单文件布局，保留参数仅为向前兼容）
- 反编译超时/取消后，后台任务经协作式取消真正中断，不再继续占用 CPU（内部行为改进，无参数变化；`timeoutSeconds` 默认值与语义不变）
- 工具描述与握手报告精简冗余措辞（移除「纯元数据」「内置」「结果缓存在内存」等实现细节表述），无功能变化

## [1.1.4] - 2026-08-11

### Added

- `signature`/`hierarchy`/`dependencies` 新增 `lines` 分页参数：结果超过 200 行时可按行号范围拉取后续（格式 `start-end`，单次最多 500 行），CLI 对应 `-s/-hc/-d` 同步支持 `-ln`

### Fixed

- `signature`/`hierarchy`/`dependencies` 超过 200 行被截断后无法续读（此前未暴露 `lines` 参数，截断即不可达），现可用 `lines` 分页拉取完整结果
- `decompile_member` 匹配数超限（>20）时返回的成员签名清单超过 200 行同样无法续读，现超限清单也支持 `lines` 分页

## [1.1.3] - 2026-08-11

### Added

- 新增元数据层结构查询组件与工具（纯 PEReader 秒回、无需 ilspycmd 安装）：
  - `signature`：输出类型全部成员（字段/方法/属性/事件）每成员一行 C# 签名，作 API 地图
  - `hierarchy`：输出基类链（上溯到 System.Object）/实现的接口/程序集内直接继承或实现它的类型
  - `dependencies`：输出成员签名（方法参数/返回、字段/属性/事件类型）引用的程序集内部类型及反向引用（不做 IL 方法体扫描）
  - `decompile_to_project`：以可编译项目形式反编译整个程序集写盘（从 decompile_to_dir 拆出）
- `decompile_member` 合并输出各成员前插入 `=== 名字 (token) ===` 分隔行，消除「散落方法体片段」无法归属的问题；匹配数超过上限（20）时仅返回成员签名清单、不启动子进程；无匹配时返回相近成员名提示；默认排除属性/事件访问器
- 输出含 `//IL_` 未解析注释时，头部信息块追加「动态类型/异常路径，仅供结构参考」提示，避免 agent 误当源码
- `list_types` 改用元数据层实现：默认过滤编译器生成类型（`<Module>`、async 状态机、lambda 显示类等），不再依赖 ilspycmd 安装

### Changed

- **工具参数瘦身（破坏性变更）**：全部工具移除 `languageVersion` 参数；`decompile_to_dir` 移除 `project` 参数（改由 `decompile_to_project` 承接）；`list_types` 移除 `timeoutSeconds`（纯元数据秒回）
- `list_types` 输出不再包含编译器生成类型（行为变化）
- `decompile_member` 默认不再返回属性/事件访问器（行为变化）
- 元数据工具（list_types/signature/hierarchy/dependencies）不再要求 ilspycmd 已安装
- 类型全名统一与 ilspycmd `-l` 输出对齐：命名空间.类型、嵌套用 `+`、泛型带 arity（如 `GenericBox\`1`），`-t` 同时接受 `+` 与 `.` 嵌套分隔符
- CLI 新增 `-s/--signatures`、`-hc/--hierarchy`、`-d/--dependencies`；移除 `-lv/--languageversion`；`-p` 改走 decompile_to_project

### Fixed

- `hierarchy` 修复泛型基类/泛型接口（TypeSpecification 实例化）丢失：泛型类型现可正确输出基类链（泛型定义在程序集内时继续上溯）、实现的泛型接口与程序集内实现者
- `signature` 修复多项渲染错误：接口实现方法不再误渲染 `sealed`（编译器将隐式接口实现标为 sealed virtual newslot，源码为普通方法）；静态属性补齐 `static`；泛型类构造函数名去掉 arity（`SimpleClient`1<T>` → `SimpleClient<T>`）；索引器渲染为 `this[参数]` 而非 `Item`
- `signature`/`decompile_member` 不再重复渲染显式接口属性/事件访问器（方法名为 `Ns.IFoo.get_Value` 时此前既当方法行又当属性行重复输出）
- `list_types` 修复嵌套编译器生成类型漏网：`<PrivateImplementationDetails>` 的嵌套 `__StaticArrayInitTypeSize` 短名不含 `<`，此前会混入输出；现按全名（含嵌套外层链）判定

## [1.1.2] - 2026-08-11

### Added

- 环境自检新增 NuGet 更新检查：检查 ilspymcp 是否有新版本，结果落盘跨进程共享（成功 TTL 24h、失败 1h 退避、失败保留旧值），避免每次会话都联网复查
- MCP 握手期经 `ServerInstructions` 注入完整环境自检报告（ilspycmd 安装/版本 + NuGet 更新状态），agent 会话起始即可感知环境；握手后台异步刷新 NuGet 磁盘缓存供下次会话

### Changed

- **check_status 不再暴露为 MCP 工具**（破坏性变更）：环境自检报告改由握手期注入 `ServerInstructions`，agent 无需手动调用；`CheckStatus` 保留供 CLI `-c/--check` 调试
- CLI `-c/--check` 调用前先刷新 NuGet 缓存（TTL/退避内不联网），无缓存记录时 NuGet 段不再永远留白

### Fixed

- 握手期 `StatusReport` 环境自检异常不再阻断 MCP 启动：降级为空注入提示，核心反编译功能不受影响

## [1.1.1] - 2026-08-10

### Changed

- decompile_to_dir 的 `nestedDirectories` 默认改为 `true`（省略即按命名空间嵌套目录输出）
- 全部工具参数描述补齐默认值说明（`lines` 缺省返回前 200 行、`project` 默认 false、`nestedDirectories` 默认 true、`languageVersion` 省略使用 ilspycmd 默认），消除 agent 对默认行为的盲区
- decompile_to_dir 的 `typeName` 参数描述注明「仅 project=false 时生效；project=true 时项目模式忽略并全量输出」，消除描述与实现不符（ilspycmd 项目模式会静默忽略 `-t`）

## [1.1.0] - 2026-08-10

### Added

- 新增 check_status 工具（CLI 同步 `-c/--check`）：环境自检——ilspycmd 是否安装、版本是否满足要求（>= 11.0，-m 单成员反编译所需）、当前 ilspymcp 是否有新版本；结果会话内缓存（仅首次真实检查），NuGet 网络失败/超时静默跳过该检查项
- MCP 工具（decompile / decompile_member / list_types / decompile_to_dir）调用支持取消：客户端取消一次调用时立即终止 ilspycmd 子进程，避免孤儿进程占用资源（内部逐层传递 CancellationToken）
- MCP 工具（decompile / list_types）输出前置头部信息块（程序集/目标/内容），明确代码归属与当前切片位置，缓存命中时同样携带
- decompile_to_dir 成功提示并入来源程序集

### Fixed

- 移除头部信息块的「参数」行：agent 面对的是 MCP 命名参数，ilspycmd 内部命令行参数（如 `-m token`、`-t`、`-l`）对 agent 无意义且会误导
- 修复 list_types 空结果（如列出不存在的实体类别）静默无提示的问题
- Program.cs 增加 MCP 装配期异常兜底（启动失败时 stderr 中文提示 + 非零退出码，不再暴露崩溃堆栈）
