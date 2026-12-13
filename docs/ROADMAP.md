<!-- 职责：维护正式开发顺序、阶段范围与验收；不写：已实现 API 合同或历史计划正文。 -->
# 开发路线图

**正式顺序**　Phase 02-R1 完成 → `phase-roadmap-rebaseline` → Phase 03 → Phase 04 → Phase 00.7 → Phase 08 → Phase 09 → Phase 10。

Phase 02-R1 主体专项审查已通过，冻结树为 `567d269bfcb66ee06a434238126b1912c0ba3d59`。文档重整仅提交路线、规范与证据供独立审查。开放问题继续跟踪。实施前先查阅[全局开发规范](development.md)、[目标架构](architecture-target.md)和[开放问题](planning/open-questions.md)。阶段编号沿用旧规划，较早的 P1–P5 等历史里程碑见[旧规划映射](planning/roadmap-mapping.md)。

Phase 00.5 已交付 Startup Hook 自动接入实现，正式包分发证据归 Phase 09。Phase 00.6 已交付公开 API 研究和命中测试、Avalonia 滚轮派发等安全子集，完整用户交互语义由 Phase 00.7 继续研究。现行实现和限制见[当前架构](architecture-current.md)。

## Phase 03 · UI 深度诊断

完善 WPF 与 Avalonia 实际运行中的布局、样式、模板、资源、主题和属性来源诊断。区分当前有效值、能举证的来源和不可观测的细节。结合现有 Binding 与属性诊断，验证不同框架版本公开 API 的观测边界。优先查 Snoop、WPF、Avalonia、Spyglass 的实现与测试，辅以 Chrome DevTools MCP、Playwright MCP 的数据表达。验收使用真实运行状态，覆盖默认值、覆盖层次、模板和主题变化等可证实案例。自动布局故障分析引擎与运行时 UI 编辑器不在范围内。

## Phase 04 · 运行时诊断

完善日志、异常、事件观察及等待，优先复用 CLR Debugger、进程内 Agent 与公开框架诊断通道，保持目标应用自身日志配置和存储行为。保留 `debug_wait`。完善 `ui_wait` 的控件出现与消失、精确目标定位、通用属性与属性变化等待，明确截止时间、取消、超时和最后可观察结果。截断、部分枚举、临时不可读和确定消失需有独立口径。业务 Getter 不作默认高频探针。

研究 Spyglass 的 Agent 内异步条件等待，先核对当前 IPC 同连接排队、取消、并发和长请求行为，实测等待对后续查询的影响。根据验证选择 Agent 内外实现、事件订阅或受控查询。UI Idle、通用 Assert 和自动业务验证工作流取消。专项复现 Phase 02-R1 属性观察取消与释放竞态，确认重复订阅、释放与泄漏情况，保留首跑和稳定性证据。Phase 08 对统一生命周期设施复验。[开放问题](planning/open-questions.md)

## Phase 00.7 · 可靠 UI 交互专项研究

让 AI 可靠执行完整的真实用户交互语义。以实际触发的控件/应用行为为验收结果，研究标准、自定义、派生和组合控件的公开交互入口。WPF 与 Avalonia 可以选用不同机制，具体虚拟鼠标或键盘实现由公开能力和实测决定。区分 Command 调用、路由事件派发和具有用户输入等价语义的操作。对做不到等价语义的场景报告实际边界。

研究 Spyglass、WPF、Avalonia 和 Playwright 的输入实现与测试，无系统输入抢占。对 WPF 和 Avalonia 重新验证前台窗口与鼠标位置均不受干扰，适当桌面环境下重跑两个 `FullLoop_NoForegroundOrCursorChange`。两项均须留下实际执行且断言通过的证据，供最终发布审查。[开放问题](planning/open-questions.md)

## Phase 05 · 暂缓

性能与网络诊断排除在本次发布范围之外。远期范围及恢复条件见 [Phase 05 远期规划](planning/deferred-performance-network.md)。

## Phase 06 · 并入 Phase 08

原 Snapshot 需求收敛为 RuntimeHistory，随 Phase 08 公共基础设施实现。Diff 暂缓，按实际调试需求和上下文消耗重新评估，范围不含通用 Diff 引擎。取消通用 Assert、Checkpoint、Restore、批量操作引擎和通用批量读取工具。现有领域查询是否支持多目标读取由 Phase 08 的真实任务验证决定。

## Phase 07 · 取消独立阶段

布局与值来源归 Phase 03，日志与异常事件及等待归 Phase 04，输入与操作证据归 Phase 00.7，客观数据查询、过滤、索引、身份关联和历史归 Phase 08 各职责；性能、网络随 Phase 05 暂缓。综合诊断与自动根因分析取消。依据可获得的旧文档逐项核销，并标明只有概括级证据的条目。[旧规划映射](planning/roadmap-mapping.md)

## Phase 08 · 公共架构与 MCP 使用体验

实施[目标架构](architecture-target.md)中的 Caching、Pagination、Formatting、RuntimeHistory、Results，以及执行生命周期与 MCP 暴露层重整。完全移除服务端能力族裁剪。依据研究核定截图的能力归类、结果表达、数据披露、握手分工和服务端是否需要渐进式披露。覆盖工具描述与默认值合同，复验 Phase 04 属性观察的取消和资源释放。

协议及软件研究以实际源码、协议交互和模型请求为证据，参考 Chrome DevTools MCP、Playwright MCP、GitHub MCP Server、Microsoft MCP、Context7、OpenCode、MCP C# SDK、CodeGraph。验收用真实 AI 开发调试任务做前后对照，覆盖 Binding、ViewModel、布局、Command、异常、静态分析、交互等待、多次重启、上下文压缩。记录握手、工具定义、结果各自的 Token，任务完成情况、调用次数、错误理解和执行性能。验收不设固定工具数量或固定 Token 削减比例，不建设独立评估平台或生产遥测。[参考源码](planning/reference-sources.md)

## Phase 09 · 发布与分发验证

复用现有发布渠道及基础设施，分发统一 MCP 包和三个 Agent NuGet 包 `SharpSight.Agent.Core`、`SharpSight.Agent.Wpf`、`SharpSight.Agent.Avalonia`。三个 Agent 包统一版本（当前工程版本 `0.2.0`，见[当前架构](architecture-current.md)），首发沿用该版本；MCP 产品独立版本。Startup Hook 随 MCP 包分发，和显式 NuGet 接入共享同一 Agent 实现。IPC 独立版本，只接受相同协议。保留现有版本检查及更新提示，不建设自动更新、独立安装器或新增 npm、Docker 等分发渠道。

对实际打包产物进行隔离安装与消费，验证宿主包、Startup Hook 与原生依赖的内容、版本及字节证据，以及 NuGet 消费、许可证和真实安装行为。计划矩阵 WPF .NET 8/10，Avalonia 11.3.0、12.0.0、12.2.1，实施时重新核对实际支持范围与测试版本。项目引用或开发目录 DLL 仅用于开发验证。Phase 09 交付包与证据供 Phase 10 审查，公开发布须经 Phase 10 并另获用户明确授权。

## Phase 10 · 最终独立审查

独立审查全量架构、源码、安全、副作用、AI 使用体验、发布产物和文档。P0、P1 清零。P2 按真实影响决定是否阻塞发布并记录依据，禁止通过降级绕过门槛。核对 Phase 00.7 双框架零干扰、Phase 08 真实 AI 任务及 Phase 09 安装证据。阶段范围仅限审查与关闭问题。公开发布须获得用户明确授权。
