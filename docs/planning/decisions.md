<!-- 职责：记录决策背景、时间与取代关系；不写：当前规范正文或实施清单。 -->
# 决策记录（DECISIONS）

> 最新在上。每项记录「决策 / 理由 / 日期 / 来源(会话)」。回答开放问题后把结论移入此处。

## D43 · 交互使用可证实的框架入口和当前目标

2026-12-11，Phase 00.7 核对 Phase 00.6 的手势探针与当前框架源码。保留公开控件语义、命令和单次路由事件。旧 `pointer-events` 可触发 Avalonia 进程内共享手势，释放 Pointer 不能取消已排队的 `Holding`，因此撤销该动作。D35 第 5 条关于 `pointer-events` 的描述属于历史。Avalonia 单次滚轮在派发前复核同实例中的实际命中，控件动作可按实例绑定的节点直接定位。现行合同见[当前架构](../architecture-current.md#进程内-api)。

同期用户确认异步优先为全局原则，并明确 Phase 08 的官方 SDK、原生工具契约及调试数据决策。现行规范及 Phase 08 待实施要求见[全局开发规范](../development.md#工程与验证)和[目标架构](../architecture-target.md#mcp-暴露层)。

## D42 · 属性观察取消回执与退订所有权分离

2026-12-10，Phase 04 依据真实命名管道交错确定。观察请求在客户端取消时以独立、有界预算发送 IPC cancel 并等待服务端回执；回执只证明服务端找到活动请求并发出了取消，不证明 UI Dispatcher 上的订阅已经退订。因此已收到回执仍报告观察结果未知，旧订阅只能在框架退订确认后释放槽位；同 Key 重试完成旧退订后，最终建立新订阅前必须重新检查原请求的取消及截止。取消通知未获回执时也保留 `OutcomeUnknown`，连接断开仍是服务端请求清理路径。Phase 04 的隔离复现确认 StartCount 增加是可能的顺序重建而非必然泄漏；独立活动计数确认该交错峰值唯一且最终释放完整。实现和测试证据见 `.review/phase-04-runtime-diagnostics/OBSERVATION_RACE_ANALYSIS.md`。Phase 08 再对统一执行设施复验。

## D41 · UI 深度诊断分离当前值、规则与资源声明

2026-12-10，来源为 Phase 03 公开 API 研究及本阶段实现。布局、属性来源、外观和资源声明按独立查询提供。WPF 依赖属性与两框架资源访问可能触发延迟对象构造，框架公开的来源元数据、样式结构、资源 Key 和已实例化节点按各自的证据报告。没有可安全证明的实际值或规则归因时返回受限结果。现行调用与边界见 [UI 深度诊断](../runtime-ui-diagnostics.md)。

## D40 · 重整全局规范与开发路线

2026-12-09，来源为用户在 `phase-roadmap-rebaseline` 会话中的正式路线要求。Phase 02-R1 主体专项审查通过后，从 tree `567d269bfcb66ee06a434238126b1912c0ba3d59` 重整文档。后续阶段承接真实运行时和静态证据的开发职责，破坏性更新无需保留旧产品契约。

全局约束、阶段顺序和 Phase 08 的公共模块分别落在[全局开发规范](../development.md)、[开发路线](../ROADMAP.md)和[目标架构](../architecture-target.md)。D30 及 D27、D35 中依赖能力族裁剪的部分是历史和当前实现背景。Phase 08 完全移除裁剪并重新验证披露。D39 的有界纯内存约束延续，统一历史保存与查询归 Phase 08 RuntimeHistory。Phase 04 的主动清空任务退出现行路线，当前 Binding 仍按实例。D37、D38 中涉及私有能力和阶段范围的旧讨论只作研究背景。

D35 的公开 API、进程内 Agent 和禁止系统物理输入边界继续有效。Phase 00.5 的自动接入已落地，D36 是初始化与依赖复用的后续收敛。其来源行所称「00.6 前置」指随后阶段开始前处理的事项。Phase 00.6 已交付研究及安全子集，完整用户交互按 Phase 00.7 实测确定，正式分发补证归 Phase 09。

本次阶段范围是文档。现状见[当前架构](../architecture-current.md)，遗留验收见[开放问题](open-questions.md)。

## D39 · 运行时诊断仅使用有界内存

> 历史决策。实例内 Binding 行为按其当前合同维护，宿主侧 RuntimeHistory 目标和阶段归属见 [D40](#d40--重整全局规范与开发路线)。

Phase 02 用户决策，2026-12-09。Binding 错误、属性与 DataContext 变化、ViewModel 状态、Command 诊断、应用日志、异常、路由事件、性能与网络、Snapshot 及后续诊断数据，均按实例保存在有界内存中。历史随应用退出或 Agent 实例结束而丢失。限制记录数量、单条大小和可变长字段，按需加总字节预算，通过聚合、淘汰和游标支持增量查询。尽早保护敏感数据并释放资源，业务对象默认弱引用。

禁止 SQLite、JSONL、诊断日志文件轮转、磁盘队列、跨重启历史和自动导出。截图显式落盘、测试日志、审查交付、必要的 Agent 发现文件及既有开发工具文件属于例外。目标应用原有日志持久化策略由应用掌握。Binding 历史沿用已复审的 256 条聚合容量，主动清空纳入 Phase 04 的统一内存诊断接口。

## D38 · 持续绑定错误采集沿用框架公开通道

> 原采集决策。后续阶段的架构、范围与许可约束见 [D40](#d40--重整全局规范与开发路线)。

Phase 01-R1 保留一个进程内 Agent。显式 NuGet 接入与 Startup Hook 走同一采集能力，历史随 Agent 实例存在。通过 `ui_binding_errors` 显式启停。WPF 尊重应用现有的绑定 trace 配置，Avalonia 使用公开日志 sink。历史以错误发生时的框架证据为准，字段进缓冲区前进行保护，当前状态由独立的绑定检查核对。具体口径见 [运行时绑定诊断](../runtime-binding-diagnostics.md)。

Avalonia 全程使用公开 API。Spyglass Advanced 的值帧和样式覆盖诊断保留为 Phase 03 的研究事项。精确补丁版本、PrivateApi、运行时私有反射和独立高级包均不采用。Phase 08 MCP 渐进式披露和 Phase 09 包发行，在各自阶段与用户单独讨论。

## D37 · 绑定诊断以框架公开证据为准

> 原诊断决策。公开 API 仍是开发边界。后续阶段要求见 [D40](#d40--重整全局规范与开发路线)。

- 决策涵盖 WPF .NET 8/10 与 Avalonia 11.3.0、12.0.0、12.2.1。共用诊断模型保留运行时观测、绑定声明和推断的出处，未公开的实际源或配置使用 `Unknown`。属性值来源保留框架原生优先级和标记。
- 显式绑定更新使用现有 Agent 的结果语义。框架调用返回只确认请求已发出，当前错误、有效目标值及可读取的源值单独举证。属性变化观察跟随一次 IPC 调用结束，无业务对象历史快照。
- 公开接口的版本差异允许两框架能力不对称。高级 Avalonia 诊断仅作 Spyglass 源码研究，私有接口、独立发包和版本兼容都留待用户审查后讨论。见 [Phase 01 设计](specs/2026-12-08-binding-diagnostics-design.md)。
- 日期 2026-12-08，来源为 Phase 01 公开 API 能力边界确认。

## D36 · 自动接入按实际初始化回执判断，不按程序集存在判断

- 决策：框架探测、Dispatcher 排队和正在初始化只属于诊断；服务端完成监听与发布后才能撤销该尝试的诊断。调用方仍用认证 IPC 验证是否可用。每次尝试持有独立的文件身份，取消、退出、失败与不支持区别记录。
- 目标已含 SharpSight 依赖时，Hook 优先复用目标实际加载上下文内兼容的生命周期入口；若显式初始化已被请求，则观察其结果，不替它重试。没有安全的复用方式就报告自动接入跳过，不替换目标程序集，也不把依赖存在解释成显式接入已经完成。
- 理由：同一 PID 可有多个加载上下文，Dispatcher 可延迟或丢弃任务，依赖可以从未被调用。这三类证据都不能证明 IPC Ready。启动授权、框架最低基线及只对新进程自动接入的边界沿用 [Phase 00.5 设计](specs/2026-12-08-startup-hook-design.md)。
- 日期：2026-12-08。来源：Phase 00.6 前置 SH-F01–F06。

## D35 · UI 自动化与截图收敛为 WPF/Avalonia 进程内 Agent-only（用户 2026-12-07）

> 本节是当时设计。能力裁剪的后续取舍及真实用户交互研究已由 [D40](#d40--重整全局规范与开发路线) 更新。

- 背景：D34 引入运行时 Agent 后仍保留「未注入走外部 UIA」「`SharpSight.Capture` 通用桌面截图」两条并行路径。用户批准最终补充：不再维护双架构，WPF/Avalonia 的 UI 自动化与截图只走进程内 Agent。
- 决策：
  1. **唯一路径**：`ui_*` 与 `screenshot` 仅对已接入 `SharpSight.Agent.Wpf` / `SharpSight.Agent.Avalonia` 的 WPF/Avalonia 进程生效。非注入应用不支持，不保留外部 UIA 回退。
  2. **删除的能力与依赖**：移除全部外部 UIA 路径（`SharpSight.UiAutomation`、FlaUI、`Interop.UIAutomationClient` 及其元素定位/pattern/事件代码）、系统物理输入、`SharpSight.Capture`，以及独立桌面/显示器/前台/外部窗口截图与 `mode=list-displays`/`mode=list-windows`。WinForms/MAUI/WinUI 不在支持面内。
  3. **保留的截图**：仅保留目标进程内 WPF/Avalonia 原生窗口/元素截图（`RenderTargetBitmap` 等公开 API），继续使用 PNG 内联/落盘双轨（原 2MB 阈值与 `filePath` 语义不变）。`HwndHost`/`NativeControlHost` 等原生子表面可能无法捕获，结果必须返回明确限制；不承诺覆盖所有自绘/原生表面。
  4. **不保留兼容参数**：`backend`、`allowPhysicalInput`、`allowDesktopFallback` 及同类兼容开关/别名一律不提供；没有隐藏回退，调用方不应期待通过参数恢复旧路径。
  5. **动作语义**：
     - `invoke` 是控件语义动作（AutomationPeer/控件 API），可能触发真实业务副作用；
     - `command` 按 `CanExecute` 执行 `ICommand`，多命令槽用 `commandName` 消歧；
     - `raise-click` 只派发 Click/控件事件（事件而非真实交互，事件处理器可能执行业务代码），结果只是 `Dispatched`，不等于业务完成；
     - `pointer-events` 仅在框架公开 API 支持时派发框架指针事件（同上，仅事件），不支持时明确返回 `Unsupported`；它**不是**虚拟指针/键盘设备；
     - 不提供右键/双击，不注入系统鼠标/键盘。
  6. **写值与提交**：`ui_input` 写框架属性；`commit=true` 使用 WPF/Avalonia 公开绑定 API（`BindingExpression.UpdateSource()` / `BindingExpressionBase.UpdateSource()`）提交，不依赖失焦、不激活窗口。无绑定、只读、`MultiBinding/PriorityBinding` 等边界返回中文说明。
  7. **前台授权仍适用**：`focus`、`windowstate` 及其他可能改变真实前台或键盘焦点的操作默认拒绝，必须显式 `allowForegroundChange=true`；该授权只表示允许改变前台/焦点，不代表隔离业务副作用。
  8. **副作用边界**：动作在目标进程内执行真实业务代码，**业务代码的副作用不能保证隔离**。结果统一为 `Completed/Dispatched/Rejected/Unsupported/Failed/OutcomeUnknown`；`Dispatched` 需再用 `ui_get`/`ui_wait` 核验，`OutcomeUnknown` 先查实际状态、不要直接重试。
  9. **注入判定**：初始化或发现阶段缺少证据（发现文件未落盘、连接暂不可用等）**不等于未注入**。`ui_instances` 的发现不代表连接已验证；无证据时返回「未发现可用 Agent，无法确认是否已注入」，允许重试或按 `instance` 明确指定，不得据此断言未接入或改走外部 UIA。
  10. **Phase 00.5 / 00.6 仅为路线，不在本决策内实施**：
      - **Phase 00.5（Startup Hook 自动注入）**：目标应用零源码/零 csproj/零 NuGet 修改；沿用目标现有目标框架，以经过验证的最低支持版本为基线；优先公开 API；不绑定具体补丁版本、不强制升级/降级目标框架；复用现有 Agent，不另起注入协议。完成度以后续实测为准。
      - **Phase 00.6（独立虚拟指针/键盘）**：独立于真实设备的虚拟指针/键盘、HitTest、路由、状态与真实设备隔离、多窗口/Popup、自定义 Canvas/节点编辑与源码验收；公开 API 优先，不承诺双框架完整能力，不采用大量私有 API。仅为路线，不宣称已实现。
  11. **RDP**：按 D34 继续废弃；不再实现 RDP ActiveX、会话内 actuator 或子会话投送。历史调研文档保留并标注，正常 CLR 调试、反编译、Engine/Session/CLI 不受影响。
- 覆盖关系：**覆盖 D34 第 2 条（未注入保留外部 UIA）与第 3 条（保留 `SharpSight.Capture`）**，以及 D34 中依赖这两条的 §4.1/§5/§7/§9 描述；**覆盖 D32 第 3 条物理输入白名单**（物理输入整体移除）。D34 第 1/4/5 条（Agent 包、RDP 废弃、CLR 暂停联动）继续有效；D30 的能力族默认值不变（`ui`/`screenshot` 仍是能力族，只是实现收敛）。（能力族机制已于 Phase 08 完全移除，见 [D40](#d40--重整全局规范与开发路线)；此句保留当时的覆盖关系。）
- 状态：已批准，本轮进入外部复审，尚未发布。实现范围见 CHANGELOG `[Unreleased]`，后续阶段见路线图。
- 日期：2026-12-07。来源：用户「阶段 00-R2 最终补充」。

## D34 · 运行时 Agent 取代 RDP Child Session（用户 2026-12-07）

> **部分已被 D35 取代（2026-12-07）**：第 2 条「未注入应用保留外部 UIA」、第 3 条「保留 `SharpSight.Capture` 与通用桌面截图」及依赖它们的设计已收敛为 WPF/Avalonia Agent-only；本条保留为历史背景。
- 背景：用户要求参考 Avalonia DevTools MCP / Spyglass 的进程内 Agent 架构，为 WPF/Avalonia 提供不抢用户鼠标、键盘、焦点与前台窗口的 UI 自动化与截图；若可行性成立则正式废弃 RDP Child Session。
- 决策：
  1. 新增 `SharpSight.Agent.Core`（协议/发现/命名管道）+ `SharpSight.Agent.Wpf` + `SharpSight.Agent.Avalonia` 三个包；MCP host 仍为唯一服务器。
  2. `ui_*` 对已注入应用优先走进程内 Agent；未注入应用保留外部 UIA。已注入应用失败时**不**静默回退到物理输入/UIA。
  3. 截图优先框架原生 `RenderTargetBitmap`（支持遮挡/非前台/最小化），保留 `SharpSight.Capture` 作为未注入应用的通用能力。
  4. **正式废弃 RDP Child Session 路线**：不再实现 RDP ActiveX、会话内 actuator、子会话投送及相关基础设施；D29/D31/D32 中依赖 RDP 隔离的部分由本条覆盖，历史调研文档保留为记录。
  5. CLR 调试暂停目标进程时，UI 工具直接返回明确限制，不自动继续、不无限等待。
- 实测依据（2026-12-07，本机）：WPF 与 Avalonia 12.2.1 均在不激活窗口、不移动光标的情况下完成绑定提交、AutomationPeer 调用、路由指针事件；`RenderTargetBitmap` 在遮挡/非前台/最小化下均输出真实内容；仅 Avalonia 还原最小化窗口会改变前台。
- 覆盖关系：**覆盖 D29（桌面隔离暂不实施）、D31（RDP 重启）、D32（功能优先、允许短暂接管焦点）** 中与 UI 隔离/物理输入相关的结论；D30 的能力族默认全开不变；CLR 调试相关能力不受影响。
- 日期：2026-12-07。来源：用户「运行时 Agent 架构重构」需求 + 本轮 spike 实测。

## D33 · 移除 debug_verify 场景复验（用户 2026-10-24）
- 背景：agent 实际使用中从未用到 `debug_verify`（用户原话「agent 场景我从来没见过用过」）；该模块生产代码 4 个文件 1322 行（占宿主 9606 行的 13.8%）、测试 1116 行，另占一个 CI 分片，且每次改 `ui_*`/断点/求值语义都要同步它的场景 schema。
- 决策：整块移除 `debug_verify`——`DebugVerifyTool` + `VerifyService` + `VerifyScenario` + `VerifyBuildRunner`，连同 4 个测试文件、CI `ui-verify` 分片、握手触发条件、README 章节与 COPY 契约。
- 理由：防回归断言应落在 `tests/` 的 xunit 里（CI 直跑、无需学独立 schema），而不是在 MCP 工具面再搭一套断言 DSL；该模块对内部开发零收益、对使用者成本高。
- 代价：破坏性变更（移除已发布能力）；使用者失去「一条调用完成 build + 断点 + 断言 → PASS/FAIL」，需自行组合 `debug_*` / `ui_*`。历史 spec/plan（`specs|plans/2026-09-0x-v1-verify-loop.md`）按纪律冻结不改，本条为现状的唯一说明。
- 同步面：CHANGELOG Breaking、README（简介/族表/工具表/示例删节）、`HandshakeText`（简介与触发条件）、`ToolFeatureRegistryTests`/`AgentCopyGuardTests`/`DotNetDebuggerMcpCmdTests`、`.github/workflows/build.yml`。
- 日期：2026-10-24。来源：用户「全部移除掉，还能简化优化我们项目」「agent 场景我从来没见过用过」。

## D32 · 功能优先：回到共享桌面，允许短暂接管焦点（用户 2026-10-24）

> **已被 D34 覆盖（2026-12-07）**：WPF/Avalonia 改走进程内运行时 Agent，不再以「允许短暂接管焦点」为前提；其中第 3 条物理输入白名单又由 D35 整体移除（不再有系统物理输入）。本条仅保留历史背景。
- 背景：RDP Child Session 隔离链路已实测可行（见 `research/08-rdp-child-session-spike.md`），但用户决定**先不做隔离**，按「共享桌面」推进；明确「不打扰用户」降级为次要目标，**功能第一**。
- 决策：
  1. `ui_input` 增加 `commit`（默认 true）：写入后把焦点移出目标控件，触发应用的 LostFocus 提交（WPF `TextBox.Text` 默认 `UpdateSourceTrigger=LostFocus`，只调 ValuePattern 时 ViewModel 拿不到新值）；该步会激活目标窗口。纯写不打扰传 `commit=false`。
  2. `ui_action clickPoint=true` 点击前先 `SetForegroundWindow` 激活目标窗口——否则第一次点击被系统「激活动作」吃掉、或打在遮挡窗口上。
  3. 物理输入面由「一律禁止」改为「白名单收敛」：`FlaUI.Core.Input`（含 `Mouse.`，用于点窗口空白处兜底）只允许 `BindingCommit.cs`、`SetForegroundWindow` 只允许 `UiPatternDispatcher.cs`；`SendInput`/`SetCursorPos` 仍禁止，真实点击仍只允许在 `PerformClickPoint` 内。护栏：`NoPhysicalInputGuardTests`（源码 + IL 双层）。
  4. 同步面：工具 `[Description]`、握手 `HandshakeText`、`README`、`src/DotNetDebuggerMcp/AGENTS.md`、CHANGELOG `[Unreleased]`。
- 覆盖关系：**覆盖 D29④ 的「默认零物理输入」承诺**——语义动作仍默认不碰光标，但写值提交与真实点击会接管焦点/前台。
- 日期：2026-10-24。来源：用户「先按照抢桌面做，优先完成功能，不打扰用户降级，功能是第一优先级别」。

## D31 · 桌面隔离重启：改用 RDP Child Session 做独立验证（用户 2026-10-24）

> **已废弃（D34，2026-12-07）**：RDP Child Session 路线不再实施；本条仅保留历史背景。
- 背景：D29 把桌面隔离列为「本轮不做」后，用户重新要求「agent 全权操作 UI 自动化、不抢用户操作」，并明确**投影画面必须流畅、填满必须等比例不变形**（排除 PrintWindow 与拉伸）。
- 决策：
  1. 隔离载体定为 **RDP Child Session**（官方 loopback 子会话，ActiveX 自带画面传输/编码/显示），不再走 `CreateDesktop`、离屏窗口 + WGC 等路径（已实测不可行：WPF 离屏不重绘、WGC 抓不到隐藏桌面）。
  2. 先在**仓库外独立 spike** `..\..\Demo\ChildSessionSpike` 把环境条件与能力边界钉死，再谈主仓接入形态；本轮主仓只收尾。
  3. 画面自适应用 `IMsRdpClient9::UpdateSessionDisplaySettings`（RDP 8.1 动态分辨率），**不用** `Disconnect/Connect`（会白屏），也不依赖 `SmartSizing`（官方未承诺保持纵横比）。
  4. 目标接入形态（待 spike 全部通过后实施）：外层 MCP host 持 RDP ActiveX 保活 + `debug_*`，会话内 actuator 跑 `ui_*`/`screenshot`，两者命名管道通信——**UIA 按会话隔离**，host 无法直接操作子会话窗口，这是形态的硬约束而非选择。
- 实测结论与硬限制：见 `research/08-rdp-child-session-spike.md`（开关权限、投送方式、UIA/截图在 Active/Disconnected 下的差异）。
- 阶段性验收（2026-10-24）：Active 子会话内 UIA（Value/Invoke）与全屏 BitBlt、整窗 WGC 全部通过；断开的子会话只剩 PrintWindow；父子会话命名管道命令通道（find/input/click/get/capture）打通。免密仍未解决（凭据委派策略/Hello-only/登录时序），暂由人工输一次。
- 日期：2026-10-24。来源：用户「继续先完善demo」+ 本轮实测。

## D30 · 能力族开关改为「默认全开 + 可选裁剪」，反编译恒启用（用户 2026-10-23）

> 历史决策。冻结树仍采用此行为，Phase 08 完全移除，见 [D40](#d40--重整全局规范与开发路线)。
- 背景：D3（`--features` 门控，2026-10-15 spec §8）原本默认只开 `decompile`，理由之一是「AI 调试会抢用户操作」。但门控只是不注册工具，用户照 README 开启后行为不变——它并不构成安全边界；反过来，默认只开反编译会让 agent 看不到动态调试/UI/截图三族，产品在工具目录里退化成反编译器。
- 决策：
  1. **未指定 `--features` → 全部能力族启用**（`FeatureFamily.All`）。
  2. **反编译族恒启用、不可关闭**：`Resolve` 返回值恒 OR 上 `Decompile`；`--features=`（空串）= 仅反编译；删除「至少启用一个族」错误（零能力已不可达）。
  3. `--features` 保留，语义为**白名单**（列出的族才注册，未列出的关闭）；未列出的族不进工具目录、握手不提。
  4. 「不抢用户操作」的安全关切不走能力门控，改由工具默认行为承担（全 UIA 语义、默认零物理输入、`clickPoint` 显式 opt-in）；硬保证见 D29。
- 覆盖关系：**覆盖 D3 的「默认只开 decompile」与「零能力报错」**；D3 的「未启用族不进目录/不提握手」纪律不变。
- 兼容性：对未显式传 `--features` 的用户是默认行为变更（工具变多）；显式传参者不受影响。本项目为个人使用，不额外做兼容层。
- 日期：2026-10-23。来源：用户「改成默认开启 MCP 所有功能，然后可选关闭。反编译默认启用并且无法关闭」。


## D29 · 桌面/会话隔离「不抢用户操作」暂不实施（用户 2026-10-23）

> **已被 D34 覆盖（2026-12-07）**：不抢用户操作的落地方案改为进程内运行时 Agent；本条保留历史调研结论。
- 背景：用户提出「AI 调试时经常抢用户操作」，要求把目标进程放到独立窗口/桌面。调研见 `research/07-desktop-isolation-options.md`（9 类形态 + 同类产品 + 本地源码取证）。
- 决策（**本轮不做**，只留结论与入口）：
  1. 验收口径是**不抢用户的鼠标/键盘/焦点**，不是「用户看不见窗口」——可见性不计。
  2. 根因判定：物理输入（`SendInput`/`SetCursorPos`）作用于**会话的输入队列**、无法按窗口限定，所以任何「无 UIA 时改走真实点击」的兜底都必然落到用户桌面；根治只有「目标自己拥有输入桌面的会话」= **RDP Child Session**（或 VM）。
  3. `CreateDesktop` **不算根治**：非输入桌面上 `SendInput` 不可用，仍只能用 UIA + 窗口消息，且失去 WGC 截图。
  4. 现状安全默认值不动：全 UIA 语义、默认零物理输入、`clickPoint=true` 仍是显式 opt-in（其实现为光标瞬移 + 真实点击，已在 `FlaUI.Core` 5.0.0 本地反编译核实）。
  5. 若将来重启：形态定为「外层 MCP host（保留 `debug_*` + 持有 RDP ActiveX 保活）+ 会话内 actuator（`ui_*`/`screenshot`/`input`，复用两个 SharpSight 库）+ 计划任务 `RunEx(TASK_RUN_USE_SESSION_ID)` 投送」，实施前先跑四项 spike（跨会话 ICorDebug attach、ActiveX 隐藏窗口保活、会话内 WGC、会话内 UIA+SendInput）。
- 日期：2026-10-23。来源：用户「收尾，先不做了」。


## D28 · Web 可视化从冻结改为完全移除（用户 2026-10-23）
- 背景：Web 展示面自 2026-09-22 起处于冻结（`src/DotNetDebugger.Web/TODO.md`），此后所有新能力（截图、`ui_*`、`debug_verify` 等）都只做 MCP 工具面；项目内 Web 可视化零使用命中 → 冻结态维护成本（每改调试会话模型都要照顾 Web 消费方）已无对应收益。
- 决策（**完全移除**，非继续冻结）：
  1. 删除 `src/DotNetDebugger.Web/`（RCL：Blazor 组件、`WebHostBootstrap`、`AgentViewContext`、`DebugViewService`、`DocumentStore`、`TypeTreeData`、`MemoryLog`、vendored Monaco 资产）与 `tests/DotNetDebugger.Web.Tests/`。
  2. 删除宿主 `Tools/Web/WebOpenTool.cs`（`web_open` 工具）、`Services/AgentViewService.cs`（仅服务 Web 的 agent 视图联动）、`Properties/launchSettings.json`、`scripts/fetch-monaco.ps1`，以及 CLI `--web` / `--web-port` 参数与双 host 并联分支。
  3. 宿主工程由 `Microsoft.NET.Sdk.Web` 改回 `Microsoft.NET.Sdk`，显式引用 `Microsoft.Extensions.Hosting` + `Microsoft.Extensions.Logging.Console`（原由 Web SDK 的 AspNetCore.App 框架引用传递提供）。
  4. **保留** `AgentActionLog` / `DebugTimeline`（`debug_timeline` 的数据源，与 Web 无关），仅清理其注释中的 Web 定位表述；`DocumentService` 同样保留（停点上下文与行断点共用）。
- 后果：能力族只剩 decompile/debug/ui/screenshot 四族（无变化，`web_open` 原本挂在 debug 族）；握手「视觉/监视」简介改为只提截图；`ToolFeatureRegistry` 不再有 `Tools.Web` 分支。
- 覆盖关系：**覆盖 D4**（WebUI 技术栈 Blazor Server + BootstrapBlazor + Monaco）与 D13 中「Web 是可选的监视器/观看席」的定位前提——Web 不再存在，agent 调试完全不需要展示面。
- 日期：2026-10-23。来源：用户指令「WEB 功能从冻结变为完全移除。项目里 web 可视化零命中 完全移除」。

## D27 · 握手 ServerInstructions 恢复覆盖全部能力族（fix wave，2026-09-24）

> 历史决策。Phase 08 实测确定握手、描述和工具披露的分工，见 [D40](#d40--重整全局规范与开发路线)。
- 背景：`docs/planning/reviews/2026-09-24-handshake-coverage-review.md` 审查发现，自 D12 把握手改为「触发条件导向、去掉工具一览」后，工具面已从「两类」扩到四族（静态分析 / 动态调试 / UI 自动化 / 视觉监视）却未同步握手——UI 自动化 `ui_*` 与一键复验 `debug_verify` 在握手中无任何触发条件、agent 无从发现；简介句也仍写死「两类能力」。
- 决策①（握手正文）：恢复覆盖全部能力族——简介句改为「四族能力」；「## 何时使用」补齐 UI 自动化（`ui_find`→`ui_action`/`ui_input`→`ui_wait`→`ui_get`）、`debug_verify` 一键复验、`debug_set` 现场改值、`debug_run_to` 运行到目标、`debug_evaluate`/`debug_object`/`debug_timeline` 等触发条件；兜底前缀句补齐 `ui`/`screenshot` 及未带前缀的静态工具。
- 决策②（纪律）：**改 MCP 工具面（新增/删除能力族或独立工作流）必须同步握手 `AppText.HandshakeFeatureIntro` 与回归断言** `DotNetDebuggerMcpCmdTests.HandshakeFeatureIntro_覆盖全部能力族触发条件`——已写入根 `AGENTS.md`「关键约束」。
- 覆盖关系：本项**扩展 D12②**（握手触发条件导向的适用范围由「反编译 / 调试两类」扩为全部能力族），D12 其余决策不变。
- 日期：2026-09-24。来源：审查 `docs/planning/reviews/2026-09-24-handshake-coverage-review.md`（P0-1 / P0-2 / P0-3 / P1-1 / P1-2 / P2-1 / P2-2）。

## D26 · DB1 停点 message 内容脱敏（fix wave，2026-09-10）

> **已失效（Phase 08）**：调试数据通用自动脱敏已取消，停点 message 原样返回；本条仅保留历史背景。现行边界见[当前架构](../architecture-current.md#调试数据与凭证)与[目标架构](../architecture-target.md#phase-08-调试数据与凭证)。

- 决策：停点 `message`（异常 Message）**改按内容形态脱敏**——`SensitiveValueRedactor.Redact(null, stop.Message)` 仅内容判定（name=null，不按名），命中给占位符；普通 message 原样。影响 `debug_state`/`debug_wait`/`debug_continue` 的停点现场输出。
- 覆盖关系：本项**覆盖 D17①「异常 Message 不脱敏」**的旧决定——安全审查（P0-1）指出异常文本常内嵌连接串/Token（`Password=…`、`Authorization: Bearer …`），与 `$exception` 变量脱敏行为不一致。
- 边界：Web 监视器与 CLI `-dbg` **仍不脱敏**（本地人类观看席，同 D17② 口径）。
- 日期：2026-09-10。来源：审查 `docs/planning/reviews/2026-09-10-sensitive-value-redactor-review.md` P0-1。

## D25 · W3 数据断点立项拍板（用户 2026-09-09）

> **未实施**：后续 spike 实测 A/B 均不可行，`dataPath` 未落地，已知写入点改用条件断点；本条仅保留历史背景。

- 决策①（节奏）：现在出实施计划，**spike 为 Task0**（A ValueBreakpoint / B OnDataBreakpoint 现代创建端 / 降级 三问实测），后续按三选一分支走（分支在计划写死），本会话不实跑 spike。
- 决策②（入口）：`debug_breakpoint_set` 加 `dataPath` 参数（A/B 任一可行时），复用 hitCount/condition/断点清单/移除体系。
- 决策③（降级）：A/B 均不可行 → 只写结论说明（局限 + 已知写入点用条件断点比较指引）进 spec/README 并转 ROADMAP；**不写新 Engine 代码**。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-w3-data-breakpoint.md`（已转正冻结）。

## D24 · V1 一键复验闭环 debug_verify 拍板（用户 2026-09-09）

> **已失效（D33）**：`debug_verify` 与场景 JSON 已整块移除；本条仅保留历史背景。

- 决策①（编译步）：v1 含**可选 build**；编译产物**自动定位**——build 成功后 verify 用 `dotnet msbuild <project> -p:Configuration=<config> -getProperty:TargetPath` 拿产物绝对路径并启动，**agent 不写路径/不查 TFM**（用户明确：编译后产物路径直接可得，不需要 agent 去查）；`target.commandLine` 写「exe 文件名+参数」（无 build 字段时支持完整路径/PATH 命令）；文件名与产物不一致中文提示；build 失败即停返错误摘要（绝不启动旧产物）。
- 决策②（场景载体）：**文件路径** `debug_verify(scenarioPath)`（.json 文件，可仓库复用；V2 录制承接同格式）。
- 决策③（失败策略）：**fail-fast**。
- 决策④（依赖）：ui.*/改值步骤**类型预留**（依赖 U1/W1，运行时未就绪明确报「依赖未就绪」）；v1 验收/先行 = 纯断点+output+evaluate 断言版（evaluate 走 P6 读值，不依赖 W1/U1）。
- **顺序变更**：原 D22④「V1 待 W1/U1/V3 落地后再计划」按用户 2026-09-09「先继续计划、都计划完成后再审查」指令调整为**本次即出实施计划**（执行仍按依赖就绪度排期）。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-v1-verify-loop.md`（已转正冻结）。

## D23 · U1 ui_invoke action 扩展 + ui_scroll（用户 2026-09-09 追加拍板）

> **已失效（D35 / U1A）**：右键/双击与物理滚轮已移除，`ui_scroll` 不再存在；交互改由语义动词、命令与单次路由事件承担。本条仅保留历史背景。

- 决策：只左键点击无法覆盖自动化场景（右键菜单/双击树项/长列表滚动定位）——v1 由三件套扩为**四件套**：
  - `ui_invoke` 加 `action = click(默认)/rightClick/doubleClick`：click 仍 InvokePattern 优先、坐标兜底；rightClick/doubleClick 无 UIA pattern，**一律物理鼠标**（`Mouse.RightClick/DoubleClick`，FlaUI main 源码已核实），返回明示「物理右键/双击可能触发系统级行为」。
  - 新 `ui_scroll(容器 index/name/type 或缺省窗口首可滚区, direction=up/down, lines=3)`：v1 **物理滚轮 `Mouse.Scroll(lines)`**（覆盖自绘/无 ScrollPattern）；ScrollPattern 自动滚动、横向、滚到控件可见（ScrollItemPattern）列 v1.5。
  - v1.5 维持：ui_input / ui_pick / 横向滚动 / 自动滚动。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-u1-ui-automation.md` §4.1/§6（已转正冻结，D22 追加）。

## D22 · U1 UI 自动化 ui_* 工具拍板（用户 2026-09-09）
- 决策①（会话依赖）：ui_find/ui_invoke/ui_wait **不需活动 debug 会话**（支持先操作 UI 再 attach）；与 debug_* 编排为宿主侧纯串联。
- 决策②（副作用护栏）：v1 = 全 ui_* 操作打 AgentActionLog + Description 明示产线副作用风险 + ui_wait 二次确认引导；不做强制动作类别声明；Consent 列 v2。
- 决策③（自动语义标注 v1 做 = 务实成员反查）：ui_find 命中后不解析 XAML/BAML，用现有 Decompiler 元数据（MemberResolver 同款）按控件 Name/Text 反查同名成员候选（Command 属性/方法/事件处理器/字段），无候选提示手动 decompile；XAML 绑定还原留 v1.5。
- 决策④（顺序）：U1 先行；V1 复验闭环待 W1/U1/V3 落地后再计划。
- 工具面（2026-09-08 已定案）：5 个，v1 做 ui_find/ui_invoke/ui_wait 三件套；ui_input/ui_pick 列 v1.5。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-u1-ui-automation.md`（已转正冻结）。

## D21 · V4 语料护栏取舍（用户 2026-09-09 拍板）
- 决策①（粒度）：只测**关键片段 Contains**（正向契约，低脆）；不用全文精确匹配。
- 决策②（强制随新工具）：debug_set/debug_object/debug_verify/ui_* 落地**强制同批补 V4 断言**（写入各实施计划收尾核对项）。
- 决策③（范围）：v1 只宿主渲染层文案（AppText/ToolParameterText 常量 + 渲染结果片段）；Engine 中文错误文案不抽常量不覆盖（ROADMAP 观察）。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-v4-copy-guard.md`（已转正冻结）。

## D19 · D2 子进程/多进程跟随 debug_processes 增强（用户 2026-09-09 拍板）
- 决策①（查询机制/落点）：父子查询用 **Toolhelp P/Invoke 落宿主**（kernel32 `CreateToolhelp32Snapshot` + `PROCESSENTRY32.th32ParentProcessID`，单次快照全表，零新包、免 WMI、免逐 pid 句柄）；spec 原「Engine 已依赖 System.Management」**查证有误**（Engine.csproj 仅 ClrDebug+DbgShim），CIM/ntdll 两路径淘汰；**Engine 零改动**。
- 决策②（入口/链深）：增强 `debug_processes`——有当前会话目标时其 .NET 子孙进程行多层缩进标注父链 + 附切换引导（停会话后 debug_attach <childPid>）；不新增 debug_children。
- 决策③（launch 提示）：v1 不主动提示（只在 debug_processes 标注）；「子进程 stdout 不在 ProcessOutputCapture 范围」边界写 README/工具描述。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-d2-child-process.md`（已转正冻结）。

## D20 · DB2 变量按名白名单读取（用户 2026-09-09 拍板）
- 决策：`debug_variables` 加 `names` 参数——逗号分隔白名单（空=全量）；精确忽略大小写匹配 局部/参数名 + `slotN` + `$exception`；>50 项拒绝；未知名反馈可用名（零值）不静默；同名跨作用域都返回。宿主渲染层过滤（Engine/Session 零改动），先白名单命中再走 DB1 脱敏。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-db2-named-whitelist.md`（已转正冻结）。

## D17 · DB1 变量敏感脱敏层边界（用户 2026-09-09 拍板）

> **已失效（Phase 08）**：DB1 通用脱敏已移除，本条仅保留历史背景；现行边界见[当前架构](../architecture-current.md#调试数据与凭证)与[目标架构](../architecture-target.md#phase-08-调试数据与凭证)。

- 决策①（覆盖范围）：v1 脱敏所有**读值渲染出口**——debug_variables 全量/children、debug_evaluate 标量+children、带变量渲染的 trace/停点上下文，外加**表达式级**绕过（debug_evaluate 表达式末段标识符敏感即脱敏）；**不脱敏**目标自身控制台输出（debug_output/timeline log）与异常 Message。
- 决策②（Web）：脱敏只在宿主 MCP 渲染层；Web 监视器（本地人类观看席）不同步。
- 决策③（规则）：移植 DebugMCP `secretRedaction.ts` 双模式全集——按名归一化 exact-match（小写去 `_`/`-`/空格，非子串）+ 按内容形态正则（PEM/JWT/AWS/GitHub/Bearer/连接串等）+ trivial/null 不动；占位符与单次提示用中文。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-db1-sensitive-redaction.md`（已转正冻结）。

## D18 · D1 对象深读 debug_object 形态（用户 2026-09-09 拍板）
- 决策①（形态）：v1 = **受控递归**下钻（修正原草案单层——与 debug_evaluate 终值对象带 children 高度重叠）：`debug_object(path, depth=2, limit=32, threadId=0)`，depth 钳制 1-6（新常量 `MaxDrillDepth`），同路径环输出 `<cyclic>`，每层 children 预算沿用 32 截断（可调 1-128，超限提示「共 N，前 M」）。
- 决策②（工具面）：独立新工具 debug_object（不与 debug_variables 二合一）；path 复用 P6 文法并支持 `$exception` 伪根与 locals/args 根；终值为标量/字符串/null 给中文提示。
- 决策③（分工）：debug_evaluate = 取值（标量主用），debug_object = 取结构（多级下钻主用），README 说明分工。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-d1-object-drill.md`（已转正冻结）。

## D16 · V3 统一时间线 debug_timeline 取舍（用户 2026-09-09 拍板）
- 决策①（事件历史容量/收录）：Session 事件历史环形 **500 条**，收录 BreakpointHit/StepCompleted/ExceptionHit/ExceptionSkipped/SessionStateChanged/EngineLog 原样 + TraceHit 轻量摘要；与既有日志 2000 / 动作 1000 / 轨迹 100 各自独立。
- 决策②（动作/轨迹/折叠）：agent 动作**入** timeline（`act` 前缀 + `kind` 可排除）；TraceHit **双轨并存**（`_traces` 消费式供 debug_wait 语义保留 + 历史存轻量摘要）；v1 **不做**连续同类聚合折叠（lines 倒序 + filter 已够）。
- 决策③（顺手项随 V3）：launch 会话 exitCode 由 `DebugSessionManager.process.Exited` 捕获存 `ActiveDebugSession`，`debug_state`/`debug_timeline` 的 Exited 行显示退出码；**attach 会话明确不覆盖**（ICorDebug 不提供退出码，提示「不可得」）。attach 到长活目标补「已附加但进程继续跑（无停点）」明确措辞（承接 R2/R3）。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-v3-timeline.md`（已转正冻结）。

## D15 · W1 现场改写 debug_set v1 边界（用户 2026-09-09 拍板）
- 决策①（覆盖承诺三档）：对象引用字段置 null、栈上值类型局部/参数、数组元素、对象内 struct 值类型字段**全进 v1**；其中数组元素写、struct 字段写、值类型局部活引用三项以实施计划首任务 spike 实测为承诺（通过即实现；失败则该目标类型降级「v1 不支持」提示，保持读链路可用）。
- 决策②（引用赋值面）：引用型目标 v1 = 置 null + **对象重定向**（`debug_set "cfg.Current" "cfg.Backup"`，源 = 另一条路径解析得到的引用地址，同帧解析回写）；不做构造新对象（func-eval 已关）。
- 决策③（新值文法）：value 文本**按目标运行时类型转换**——文法 = P6 字面量扩展小数数字（`1000m`/`0.5`/`-1` 按目标数值类型解析）+ true/false/null；字符串目标仅置 null（内容构造需 func-eval）；枚举按底层整数值。
- 工具面：新工具 `debug_set(path, value, threadId=0)`（读写分离于 debug_evaluate），返回必带**原值回显**防 agent 误判；Description/README 明示「写进程内存可能崩目标、写后不校验」风险。
- 日期：2026-09-09。来源：spec `docs/planning/specs/2026-09-08-w1-set-value.md`（已转正冻结）。

## D13 · P4 Web 定位澄清 + #2/#3 高层编排参考 PTC（用户 2026-09-05）
- **产品定位澄清（用户）**：反编译与动态调试都是给 **agent** 用的，人类经对话与 agent 交互；**WebUI 主要目的是可视化 agent 在干什么**（监视器，非人工操作台）。因此 #2「Web 页内反编译+调试联动」应重新理解为 **agent 动作实时可视化**（agent 反编译了什么/断点设哪/停在哪，Web 同步画出），而非人工在 Web 上点按钮。
- **#3 高层编排工具参考（用户点名，防忘）**：DeepSeek Harness 的 **PTC 模式**（Programmatic Tool Calling，即 Code Mode）与 Anthropic Advanced Tool Use / OpenAI Responses API 同款能力——**模型写一段程序（TS/Python）批量编排工具调用**（循环/分支/汇总/过滤），工具表折叠成一个 `run_code`，其余工具作为生成的 SDK。效果：N 次往返 → 1 次代码执行，token 降 17-37%（模型只返回自己 curate 的结果）。
- **重要边界**：PTC 是**宿主（opencode/DeepSeek Harness 侧）的呈现模式**，非 MCP server 职责——我们的 server 提供工具，宿主决定怎么呈现。若我们自己做「高层编排」，应参考 PTC 思路提供**批量/组合型工具**（如一次反编译+签名+断点定位汇总），但需实践评估是否正优化（生成代码 token > 多轮调用即负优化，腾讯云拆解文章实证）。
- 待办：#2（agent 动作可视化）与 #3（高层编排，参考 PTC）均未实现，P4.2 或后续；事件日志/agent 轨迹时间线同列为可选待办。
- 日期：2026-09-05。

## D12 · P3 调试工具面与握手简介（用户拍板）
- 决策：调试 MCP 工具用 `debug_*` 前缀（debug_launch/attach/disconnect/state/breakpoint_*/continue/step/stack/threads/variables/exceptions）。
- 决策：控制工具（launch/continue/step）**异步返回 + 默认 timeoutSeconds 参数**；停点信息经查询工具（debug_state/debug_stack/debug_variables）获取，控制工具不等停。
- 决策：**握手 ServerInstructions 改为触发条件导向**——去掉「工具一览」，只留「## 何时使用」（反编译/调试两类场景触发条件），agent 经 MCP 工具目录发现工具。
- 日期：2026-09-05。

## D11 · P2 测试目标与验证形态、交付边界（用户拍板）
- 决策：**P2 单测调试目标 = generate-testdata.ps1 追加生成 `DebugTarget.exe`**（含固定方法/断点锚点/按需跑固定逻辑等待断点；沿用脚本生成+git 忽略模式，token 稳定可预测）。
- 决策：**Engine 验证形态 = 测试进程直接 attach**（xUnit 测试进程作为调试器宿主，启动 DebugTarget 子进程并 attach；符合真实形态：宿主进程调 ClrDebug attach 子进程）。
- 决策：**P2 交付边界 = Engine 库 + 单测 + CLI 驱动调试命令**（宿主 `-dbg` 子命令供手动验证；MCP 调试工具面留 P3）。
- 日期：2026-09-05。

## D10 · P1 测试样本命名空间保留（用户拍板）
- 决策：tests/TestData 样本命名空间 `ILSpyMcp.Samples`/`ILSpyMcp.SamplesExt` 与 dll 名 `ILSpyMcp.TestSamples(.Ext).dll` **保留不变**（后续再改）。产品代码/配置已全部脱钩新名；测试样本是虚构隔离程序集，不影响脱钩目标。
- 理由：改动面最小、回归风险低（改名需动 40 文件/312 处断言 + 重新生成 dll）。
- 后续改时联动：generate-testdata.ps1、Client Cases、Tests 全部 `ILSpyMcp.Samples*` 字符串、TestDataPaths/TestDataHelper/TestAssemblyWriter、`.gitignore` 无关。
- 日期：2026-09-05。
- **已撤销（2026-09-06）**：测试样本统一改名 `DotNetDebuggerMcp.Samples`/`SamplesExt`/`TestSamples(.Ext)`，dll 重生成；标识符常量化（generate-testdata.ps1 顶部变量 + 各 TestDataPaths.cs/TestDataHelper.cs 共享常量 + TestAssemblyWriter 引用），后续改名只动常量一处。

## D1 · 三项目模块化拆分（用户拍板）
- 决策：现 ilspy（反编译/静态分析）**改名保留为子项目 A**；**新增子项目 B 动态调试引擎**（dnSpyEx 式，先实现）；**主项目作为对外 MCP 服务 + 拉起 WebUI** 渲染 agent 主导的调试过程；主项目引用两个子项目，模块化开发。先实现动态调试，再做主项目整合。
- 理由：反编译功能已完善，只缺动态调试；模块化便于独立演进与复用（CLI/测试/CI 各自独立）。
- 日期：2026-09-05。

## D2 · 规划文档落盘拆分策略（用户拍板）
- 决策：超大型计划配套调研/决策/计划文档**持续落盘**；**按主题拆多文件**（本目录 + research/），单文件不无限膨胀；README.md 作导航地图。
- 理由：防止会话上下文丢失；多文件便于外部引用与分工。
- 日期：2026-09-05。

## D3 · 动态调试技术主通道（调研结论，已确认）
- 决策（建议）：`ClrDebug (MIT)` + `Microsoft.Diagnostics.DbgShim (MIT)` + 自研 ICorDebug 事件循环/断点/栈帧/值树/求值子集。dnSpyEx(GPL)/debug-mcp(AGPL) 只 clean-room 参考不链接不抄码。
- 理由：活动调试唯一下层通道是 ICorDebug；ClrDebug 是 MIT 全量 COM 封装底座；自研量级被 debug-mcp/sharpdbg 证明可行（1 人维护规模）。
- 状态：**已确认**（用户 2026-09-05；原 open-questions.md #1）。
- 日期：2026-09-05。

## D7 · 实施节奏与文档拆分（用户拍板）
- 决策：**先引擎/MCP 后 Web**：M1–M2 专注动态调试引擎 + MCP 工具面（无 Web），跑稳后 M3 再上 WebUI。Web 设计在 M3 前单独细化。
- 决策：**总览 spec + 多份实施计划**（按里程碑拆）：一份总览设计文档 + 分阶段实施计划（阶段一 改名+仓库拆分 / 阶段二 动态调试引擎 / 阶段三 MCP 工具面 / 阶段四 WebUI），每阶段独立落地交付。
- 理由：超大计划降低单文档规模与跨会话上下文压力；每阶段可独立 review/交付。
- 日期：2026-09-05。

## D9 · P1 执行策略（用户拍板）
- 决策：**同仓重建**——在现有 git 仓库内新建目标 5 项目结构（`src/DotNetDebugger.Decompiler`、`src/DotNetDebugger.Engine`、`src/DotNetDebugger.Session`、`src/DotNetDebugger.Web`、`src/DotNetDebuggerMcp`），源码按归属拷贝进对应新项目并一次性替换命名空间，编译+全量测试+Client 端到端验证绿后删旧 `src/ILSpyMcp/`、`src/ILSpyMcp.Client/`、`tests/ILSpyMcp.Tests/` 结构。
- 理由：保留 git 历史与既有配置；避开「活结构上做手术」的中间态；从第一天就是干净 5 项目布局，编译错误直指目标文件。
- 执行顺序：**先重建目标结构并验证，再删旧**（不是边改边拆）。
- 日期：2026-09-05。

## D8 · 解决方案项目拆分（用户拍板）
- 决策：**5 项目（一个 exe + 4 库）**，进程永远是一个宿主 exe；拆的是程序集。MCP 与 Web 不拆进程（共享会话）。
  | # | 程序集 | 类型 | 职责 | 依赖 |
  |---|---|---|---|---|
  | 1 | `DotNetDebugger.Decompiler` | 库 | 反编译/静态分析（现 ILSpyMcp 全量迁入） | 无内部依赖 |
  | 2 | `DotNetDebugger.Engine` | 库 | 调试引擎底层：ClrDebug 封装、断点/步进/栈/值/异常 | ClrDebug、DbgShim |
  | 3 | `DotNetDebugger.Session` | 库 | 会话服务：命令串行化 + DebugEvent 事件总线 + 状态快照 + agent 轨迹日志 + token/IL→反编译行映射 | Engine + Decompiler |
  | 4 | `DotNetDebugger.Web` | 库 | WebUI host：Blazor Server + BootstrapBlazor + Monaco 互操作（宿主 exe 内嵌 Kestrel） | Session + Decompiler |
  | 5 | `DotNetDebuggerMcp` | **exe (tool)** | 装配根：CLI + MCP 工具注册 + 握手 + 拉起 Session/Web | 引 1-4 |
- Session 独立价值：MCP 与 Web 共同依赖的「会话 API」层；Engine 保持纯底层可替换；agent 轨迹日志（Web 回放数据源）不污染引擎。
- 理由：进程合一避免跨进程事件同步；程序集分层清晰各层独立测试。
- 日期：2026-09-05。

## D6 · 命名决策（用户拍板）
- 决策：主项目/仓库名 **DotNet-Debugger-MCP**。用户明确：「就 DotNet-Debugger-MCP 了」（2026-09-05）。
- 完整映射（**按 D8 五项目版定稿**）：
  | 对象 | 命名 |
  |---|---|
  | GitHub 仓库 | `DotNet-Debugger-MCP`（原 ILSpyMcp，rename 保留跳转） |
  | 解决方案 | `DotNetDebuggerMcp.slnx` |
  | 子项目 1 反编译/静态分析库 | `src/DotNetDebugger.Decompiler/`，命名空间 `DotNetDebugger.Decompiler` |
  | 子项目 2 调试引擎库 | `src/DotNetDebugger.Engine/`，命名空间 `DotNetDebugger.Engine` |
  | 子项目 3 会话服务库 | `src/DotNetDebugger.Session/`，命名空间 `DotNetDebugger.Session` |
  | 子项目 4 WebUI 库 | `src/DotNetDebugger.Web/`，命名空间 `DotNetDebugger.Web` |
  | 子项目 5 宿主 exe (tool) | `src/DotNetDebuggerMcp/`，命名空间 `DotNetDebuggerMcp` |
  | 主 NuGet 包 / CLI 命令 | `dotnet-debugger-mcp`（PackAsTool；ToolCommandName 同） |
  | MCP server 注册名 | 建议 `dotnetdebugger`（工具前缀 `dotnetdebugger_*`；待实施确认） |
  | 测试 | `tests/` 各项目对应 `*.Tests`（InternalsVisibleTo 同步） |
  | Client 端到端 | `src/DotNetDebuggerMcp.Client/`（或并入宿主测试，待实施确认） |
- 理由：用户拍板；5 项目程序集（D8）+ 统一词干；反编译与调试经 Session 汇集于宿主 exe。
- 日期：2026-09-05。

## D5 · v1 动态调试引擎能力范围（用户拍板）
- 决策：**v1 = 最小但完整的 agent 调试闭环**：
  1. 会话管理：启动进程 / 附加已运行进程 / 断开
  2. 断点：按方法 token + IL offset（复用现有元数据层定位）+ continue + 命中事件
  3. 单步：step into / over / out
  4. 状态读取：线程列表 → 调用栈（每帧：方法 + IL offset → 反编译行映射）→ 局部变量/参数（标量 + 简单对象首层字段）
  5. first-chance 异常断点（类型过滤）
  6. 统一 DebugEvent 事件流（Channel），同一事件源喂 MCP 与 Web
- **v2 再上**：表达式求值（安全子集）、PDB 行断点、模块延迟绑定。
- 理由：1–6 覆盖 agent 自主调试一个 bug 的全部动作；求值/行断点是最大工作量（+1–1.5 人月），后置让闭环先转起来。
- 日期：2026-09-05。

## D4 · WebUI 技术栈（定稿：Blazor Server + BootstrapBlazor + Monaco 互操作）
- 状态：**已定稿**（2026-09-05）。
- 决策：
  1. **Web 前端 = Blazor Server + BootstrapBlazor 组件库**（纯 .NET 全栈，替代 React/SSE 组合 A；用户选择，理由：.NET 生态、有 BB skills）。
  2. **代码视图 = Monaco 作 Blazor JS 互操作组件**（用户拍板）：C# 侧封装，JS 只作 Monaco 宿主；read-only + deltaDecorations 断点/当前行/滚动定位；可参考现成封装（BlazorMonaco）；不引 React/Vite，JS 资产预编译静态托管。
  3. **推送 = Blazor Server SignalR 电路**承载调试事件（Session Channel → 组件刷新），省去自研 SSE+快照协议。
- 已查证（bb-llms，2026-09-05）：BB 无代码编辑器/高亮组件（editor→EditorForm；code/highlight 空；textarea→Textarea）。
- 遗留：各面板具体用哪些 BB 组件 → P4 细化 spec 时定；事件→Blazor 刷新机制（IAsyncEnumerable/订阅）P4 细化。
- 日期：2026-09-05。

## D14 · 二次改名去连字符统一为 DotNetDebuggerMcp（用户拍板）
- 决策：仓库 / NuGet 包 id / CLI 命令 / MCP 注册名去连字符，统一为 **`DotNetDebuggerMcp`**（人类可读产品名 `DotNet Debugger MCP`）。GitHub 仓库 URL 中大写段随之改（如 `github.com/Just-Silver/DotNetDebuggerMcp`）。
- 决策：测试数据 `ILSpyMcp.Samples`/`ILSpyMcp.SamplesExt`/`ILSpyMcp.TestSamples(.Ext).dll` → **`DotNetDebuggerMcp.Samples`/`SamplesExt`/`TestSamples(.Ext)`** 并重生成 dll；标识符常量化（generate-testdata.ps1 顶部变量 + 各 TestDataPaths.cs/TestDataHelper.cs 共享常量 + TestAssemblyWriter 引用），后续改名只动常量一处（D10 撤销项同步落地）。
- 理由：代码标识符去连字符消除工具命令/NuGet 包名与大小写拼写不一致带来的歧义；测试样本命名空间与产品代码统一词干（D10 原本「保留」的暂缓项到期）。
- 日期：2026-09-06。
