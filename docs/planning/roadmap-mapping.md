<!-- 职责：旧规划（旧 Phase 00.7/03–10 及 P1–P5 等历史编号）到新路线的逐项映射与证据核销；不写：阶段实施任务、规范正文与新阶段设计。 -->
# 旧规划映射（ROADMAP MAPPING）

> 供[开发路线](../ROADMAP.md)「旧规划映射」入口引用：记录旧规划主体的位置或缺失、旧需求逐项去向，以及历史编号与新 Phase 编号的区分。证据不足处明确标注级别，不补写旧文档没有的原文。

## 1. 证据基准与级别

- **冻结树** `567d269bfcb66ee06a434238126b1912c0ba3d59`（Phase 02-R1 主体专项审查通过后的基线，见 [D40](decisions.md)；`git cat-file -t` 为 **tree 对象**，非 commit）。旧规划正文以 `git show 567d269:docs/ROADMAP.md`（80 行）与该树的 `docs/planning/decisions.md` 为准。
- **搜索范围**：当前工作区 `docs/`、`src/`、`tests/` 全部 Markdown；`.review/` 各阶段审查目录（含 `.review/work/` 工作树快照，作旁证）；git 对象与历史（`git grep <tree>`、`git log --all -S`、`git diff HEAD <tree>`）。
- **证据级别**：
  - **原文级**——旧文档有可逐字引用的完整句子；
  - **概括级**——旧文档只有短语级描述，无细化条目；
  - **缺失**——旧文档（含全部已检索的 git 历史与 `.review` 快照）未找到，需求来自用户明确列出或新路线文档。

## 2. 旧规划主体位置盘点（逐 Phase）

**结论：Phase 00.7/03/04/05/06/07/08/09/10 均无专属 spec 或实施计划。** `docs/planning/specs/` 与 `docs/planning/plans/` 的全量文件清单（见 [specs/README.md](specs/README.md)）不含上述任一阶段的专项文档；最邻近的材料是 `specs/2026-12-08-startup-hook-design.md`（00.5）、`specs/2026-12-08-binding-diagnostics-design.md`（01）与 `.review/phase-02*`（02/02-R1 设计与审查）。旧正文唯一载体是冻结树的 `docs/ROADMAP.md`。

| 旧 Phase | 位置（冻结树） | 旧原文（摘录） | 级别 |
|---|---|---|---|
| 00.7 | ROADMAP L24–26 | 标题「统一交互能力与自定义控件操作研究」；正文「独立研究自定义控件的可靠业务交互方式，包括标准控件组合、继承体系、公开控件 API、Command 和运行时对象。立项及实现另行评估。」 | 原文级（全文仅 1 条 bullet） |
| 03 | ROADMAP L15、L34；decisions D38 | 「Phase 03 布局、样式、模板、资源与主题」；「Phase 03 根据实际的样式覆盖诊断需求评估 Spyglass Advanced 值帧方案」；D38「Spyglass Advanced 的值帧和样式覆盖诊断保留为 Phase 03 的研究事项」 | 概括级 |
| 04 | ROADMAP L15；decisions D39 | 「Phase 04 日志、异常与事件追踪，建设统一内存诊断和主动清空」；D39「主动清空纳入 Phase 04 的统一内存诊断接口」 | 概括级 |
| 05 | ROADMAP L15 | 「Phase 05 性能与网络诊断」 | 概括级（仅词组） |
| 06 | ROADMAP L15；decisions D39 | 「Phase 06 Snapshot、Diff 与 Assert」；D39 将「Snapshot 及后续诊断数据」纳入有界内存约束 | 概括级（仅词组） |
| 07 | ROADMAP L15 | 「Phase 07 高级诊断」——工作区、`.review/` 与全部 git 历史（`git log --all -S "Phase 07"`、`-S "高级诊断"`）均仅此一处 | 概括级（仅词组；**子项分解原文不存在**） |
| 08 | ROADMAP L16；decisions D38 | 「全仓库 MCP 渐进式披露」；「两项均需先由用户参与交互式架构讨论，未确定具体方案」；D38「Phase 08 MCP 渐进式披露和 Phase 09 包发行，在各自阶段与用户单独讨论」 | 概括级（原文自述未定方案） |
| 09 | ROADMAP L16；decisions D38 | 「NuGet 发行、CI/CD 和预发布」 | 概括级（原文自述未定方案） |
| 10 | ROADMAP L16 | 「最终安全、代码审查与正式发布」 | 概括级 |

历史快照旁证：`.review/phase-00-6-virtual-input/ROADMAP.md` L15 保存了更早措辞（「Phase 02 ViewModel、Command 与对象检查」，尚无 DataContext），`.review/work/` 下各阶段工作树内的 `docs/ROADMAP.md` 副本与上表一致或更早——**均无更细的 Phase 03–10 正文**。

**载体性质**：`git diff HEAD 567d269 -- docs/ROADMAP.md docs/planning/decisions.md` 显示冻结树相对 HEAD 在这两文件各有新增（ROADMAP +31 行、decisions +72 行）。`git log --all -S` 未在可达历史找到上述阶段标题或 D39 标题的对应变更。冻结树和审查快照提供实际旧文档证据，HEAD（`495738e`，v2.5.1）不含该批运行时 Agent 路线段。

## 3. 新旧路线映射

正式顺序（新 ROADMAP）：**Phase 02-R1 完成 → `phase-roadmap-rebaseline`（文档重整，即本阶段）→ Phase 03 → Phase 04 → Phase 00.7 → Phase 08 → Phase 09 → Phase 10**。阶段编号沿用旧规划，范围以新路线为准。

| 旧 Phase | 新去向 | 主要依据 |
|---|---|---|
| 00.5 | 自动接入已实现。正式宿主分发和包字节证据进入 Phase 09 | 旧 ROADMAP「Phase 00.5」、D36、`specs/2026-12-08-startup-hook-design.md` 及 `.review/phase-00-5-startup-hook/`。冻结链验证 Startup Hook 分片，真实宿主包为独立开放项。 |
| 00.6 | 已完成公开 API 研究和安全子集。完整交互语义继续在 Phase 00.7 研究 | 旧 ROADMAP「进程内框架输入研究与安全子集」与 `.review/phase-00-6-virtual-input/`。保留命中测试与 Avalonia 滚轮派发的证据，并继续验证双框架零干扰。 |
| 00.7 | Phase 00.7 可靠 UI 交互专项研究（Phase 04 之后） | 新 ROADMAP「Phase 00.7」节：真实用户交互语义验收、公开交互入口研究、无系统输入抢占、双框架重验 `FullLoop_NoForegroundOrCursorChange`；D40「Phase 00.7 以真实用户交互语义实测确定实现」。旧 00.7 的研究主题（自定义控件/公开 API/Command）被承接。双零干扰重验证据基础：`.review/phase-00-6-virtual-input/NON_INTERFERENCE_REPORT.md` 与 `tests/DotNetDebuggerMcp.Tests/RuntimeAgentTests.cs` 的两个用例 |
| 03 | Phase 03 UI 深度诊断 | 新 ROADMAP「Phase 03」节：在旧「布局、样式、模板、资源与主题」上补属性来源与可证实/不可观测边界、框架版本公开 API 观测边界；Spyglass 研究承接 D38；排除自动布局故障分析引擎与运行时 UI 编辑器 |
| 04 | Phase 04 运行时诊断 | 新 ROADMAP「Phase 04」节：日志/异常/事件观察及等待、`debug_wait` 保留、`ui_wait` 完善、Spyglass 异步条件等待研究、**属性观察取消与释放竞态专项复现**（证据出处：`.review/phase-02-r1-viewmodel/FINDINGS_RESOLUTION.md` R1-12「单次通过不能证明该竞态消失，R1 沿用现有属性观察实现」）；D40：D39 的 Phase 04 统一历史管理随 06 并入 08 重新划分，主动清空不构成本次发行承诺；UI Idle、通用 Assert、自动业务验证工作流取消 |
| 05 | 暂缓，独立远期文档 [deferred-performance-network.md](deferred-performance-network.md) | 新 ROADMAP「Phase 05 · 暂缓」节；远期文档已存在（职责：保留远期范围与重启条件，禁止预留基础设施） |
| 06 | 并入 Phase 08 | 新 ROADMAP「Phase 06 · 并入 Phase 08」节，逐项处置见 §5 |
| 07 | 取消独立阶段，子项分流 03/04/00.7/08/05 | 新 ROADMAP「Phase 07 · 取消独立阶段」节，逐项核销见 §4 |
| 08 | Phase 08 公共架构与 MCP 使用体验 | 新 ROADMAP「Phase 08」节 + [目标架构](../architecture-target.md)：Caching、Pagination、Formatting、RuntimeHistory、Results、执行生命周期与 MCP 暴露层重整、完全移除服务端能力族裁剪、握手/披露核定、真实 AI 任务验收；D40「Phase 08 完全移除裁剪并重新验证披露」。**注意**：旧原文「全仓库 MCP 渐进式披露」在新路线降为待研究核定项，非承诺 |
| 09 | Phase 09 发布与分发验证 | 新 ROADMAP「Phase 09」节：统一 MCP 包 + 三个 Agent NuGet 包（首发 `0.1.0`）、Startup Hook 随包、IPC 只接受相同协议、隔离安装消费验证。现有 `v*` 标签路径及授权条件见[全局开发规范](../development.md#工程与验证)。旧证据仅概括级 |
| 10 | Phase 10 最终独立审查 | 新 ROADMAP「Phase 10」节：全量独立审查、P0/P1 清零、P2 口径、核对 00.7/08/09 证据、发布须用户明确授权。旧证据仅概括级；`.review/delivery/*` 的逐阶段交付审查包是既有实践基础 |

## 4. Phase 07 子项逐项核销

可定位的旧 Phase 07 正文只有「高级诊断」。下表用可追溯的客观需求和用户明确取消的系统逐项核销，旧依据来源另列。无法证明这些条目是旧 Phase 07 的原始子项。

| 核销主题 | 新去向 | 旧证据 | 级别 |
|---|---|---|---|
| 布局与值来源 | Phase 03 | 布局侧：ROADMAP L15「布局、样式、模板、资源与主题」；值来源侧属 Phase 01 已交付范围（旧 L31「追踪 `DependencyProperty` / `AvaloniaProperty` 的值来源及优先级」）。「布局与值来源」作为 07 子项的原文未找到 | 概括级（子项名缺失） |
| 日志与异常事件及等待 | Phase 04 | ROADMAP L15「日志、异常与事件追踪」+「统一内存诊断和主动清空」；「等待」在旧文档只以已实现工具（`debug_wait`/`ui_wait`）形式存在，无 07 条目原文 | 概括级（「等待」子项缺失） |
| 输入与操作证据 | Phase 00.7 | ROADMAP L26 完整 bullet（标准控件组合、继承体系、公开控件 API、Command 和运行时对象） | 原文级（主题对应）；「输入与操作证据」措辞来自新路线 |
| 客观数据查询、过滤、索引、身份关联和历史 | Phase 08 | 旧 08 只有「全仓库 MCP 渐进式披露」；查询/过滤/索引/身份关联在旧文档无原文；「历史」仅可旁证于 D39 的有界内存历史约束 | 缺失～概括级（仅「历史」有 D39 旁证） |
| 性能、网络 | Phase 05 暂缓 | ROADMAP L15「Phase 05 性能与网络诊断」 | 原文级（词组） |
| 综合诊断与自动根因分析 | 取消 | 冻结树全量 `git grep -E "根因\|综合诊断"` 仅命中无关上下文（CHANGELOG/调研/代码注释），无规划原文；唯一旧原文是「Phase 07 高级诊断」。取消决定见新 ROADMAP 07 节与[全局开发规范](../development.md)「产品职责」（综合诊断、自动根因分析、自动业务决策系统不在产品范围） | 缺失（取消决定来自用户/新路线） |

## 5. Phase 06 取消与暂缓项核销

新 ROADMAP「Phase 06 · 并入 Phase 08」节的逐项处置：

| 项 | 处置 | 旧证据 | 级别 |
|---|---|---|---|
| Snapshot | 收敛为 RuntimeHistory，随 Phase 08 公共基础设施实现 | ROADMAP L15「Phase 06 Snapshot、Diff 与 Assert」；D39 将 Snapshot 类数据纳入有界内存约束 | 概括级（「RuntimeHistory」为新词，旧文档无） |
| Diff | 暂缓，按实际调试需求与上下文消耗重新评估；不含通用 Diff 引擎 | 同句含「Diff」 | 原文级（词组） |
| 通用 Assert | 取消（Phase 04 一并取消「通用 Assert」） | 同句含「Assert」 | 原文级（词组） |
| Checkpoint | 取消 | 冻结树 `git grep Checkpoint` 仅命中无关实现/文档，无规划原文 | 缺失（用户列出） |
| Restore | 取消 | 冻结树仅命中 `RestoreStyle` 等无关实现 | 缺失（用户列出） |
| 批量操作引擎 | 取消 | 无旧原文 | 缺失（用户列出） |
| 通用批量读取工具 | 取消；现有领域查询是否支持多目标读取由 Phase 08 真实任务验证决定 | 无旧原文 | 缺失（用户列出） |

## 6. 跨阶段约束：无兼容 / 无私有 API / 无物理输入

| 约束 | 新依据 | 旧对应证据 |
|---|---|---|
| **无兼容** | [全局开发规范](../development.md)「破坏性更新」：禁止兼容层、别名、过渡接口、双重实现、废弃备用路径、历史配置迁移、旧 IPC 转换及已取消功能的空接口；D40「破坏性更新无需保留旧产品契约」；D35 第 4 条不保留 `backend`/`allowPhysicalInput`/`allowDesktopFallback` 等兼容参数 | 旧侧无「无兼容」原文；最接近的是 D37「版本兼容都留待用户审查后讨论」（旧：留待讨论，非已决） |
| **无私有 API** | development.md「不得以私有接口绕过公开能力边界」；D38「精确补丁版本、PrivateApi、运行时私有反射和独立高级包均不采用」 | D37「私有接口、独立发包和版本兼容都留待用户审查后讨论」；旧 Phase 00.6 节「不采用大量私有 API」（冻结树 ROADMAP L22 所在节） |
| **无物理输入** | development.md「物理输入抢占已退出产品范围」；D35 第 2 条移除系统物理输入、第 5 条「不注入系统鼠标/键盘」、`pointer-events`「不是虚拟指针/键盘设备」；D40「D35 的公开 API、进程内 Agent 和禁止系统物理输入边界继续有效」 | 旧 Phase 00.6 节「独立于真实设备的虚拟指针/键盘……与真实设备隔离」及「当前公开 API 无法支持完整独立虚拟指针和键盘……」（冻结树 ROADMAP L18–22）；D32 物理输入白名单已被 D35 覆盖 |

## 7. 历史编号盘点（不与新 Phase 混淆）

| 旧编号体系 | 含义 | 出处 | 状态 |
|---|---|---|---|
| **P1–P5** | 2026-09-05 大重构里程碑：P1 改名拆分 / P2 引擎 v1 / P3 会话+MCP 工具面 / P4 WebUI（P4-1、P4-2）/ P5 打磨发布 | `01-vision-and-scope.md` §6 里程碑表；`README.md` 当前状态 | 全部完成，历史 |
| **P1–P9** | 2026-09-06 调试体验升级批次（stdout 转发、异常现场、行断点……launch 早期断点） | 旧 ROADMAP「v2 候选」注（冻结树 L38） | 全部完成 |
| **P1/P2 批次** | 2026-09-09 立项批次：W1/V3/DB1/D1/D2；DB2/V4 | `README.md` 当前状态 L16–17 | 已实施 |
| **W/V/DB/D/U/R + 数字** | spec 前缀：W1–W3、V1–V4、DB1–DB2、D1–D2、U1/U1A、R5/R6 等 | `specs/README.md` | 已实施或转远期 |
| **反馈 P1–P7** | 2026-10-15 agent 使用反馈修复批次（与里程碑 P1–P5 同形不同义） | `specs/2026-10-15-agent-usage-feedback-fixes.md` | 已完成 |
| **R1/R2 审查轮次** | 独立/外部审查轮次与加固：Phase 00-R1/00-R2、01-R1、02-R1 等 | `.review/delivery/*` 各阶段 zip | 进行中（02-R1 已通过） |
| **D1–D40** | 决策编号（D34–D39 仅存在于冻结树，D40 为本次重整） | `decisions.md` | 持续 |
| **SH-F01–F06、R2-F01–F08、R1-01–R1-12** | 各阶段审查发现编号 | decisions D35/D36；`.review/*/FINDINGS_RESOLUTION.md` | 已关闭或留待对应阶段 |

> 新路线沿用旧 Phase 编号（新 ROADMAP 说明），但范围以新路线为准；`P*`、`R*`、`D*`、`W/V/DB/U*` 等旧编号与 Phase 编号分属不同体系，见上表，勿互相代入。

## 8. 旧路线的其他候选

| 旧候选 | 新路线处置 |
|---|---|
| Popup/多窗批量截图、坐标映射 | Phase 00.7 研究真实交互的根和坐标证据。Phase 08 评估截图归类及领域查询范围。批量截图暂无实施承诺，无通用批量引擎。 |
| `HwndHost`/`NativeControlHost` 原生子表面 | 保留现行截图限制，公开 API 新证据出现时再评估。禁用外部截图或物理输入回退。 |
| 多实例默认选择、`ui_attach` 实例管理 | Phase 08 评估现有工具对真实实例身份的表达。无新增管理工具承诺。 |
| EventPipe/ClrMD 旁路观察 | Phase 04 可按真实日志和异常需求调查；性能及网络部分继续暂缓至 Phase 05。 |
| 多调试会话并行 | 保留远期候选。现行能力以实际可达会话为准，暂无独立发行目标。 |
| async 单步、Runtime Async V2、状态机源码还原、帧选择 | 保留为远期 CLR 客观信息候选，先验证现行调试任务是否受限。旧 IL 视图方向已撤销。 |
| 握手操作序列、体验语料与工具触发 | Phase 08 用真实任务核定披露与结果表达。客户端自行判断完成状态。 |
| field-journal 自动沉淀 | 自动收录 AI 经验和对话排除于本次产品及 RuntimeHistory。 |
| 崩溃 dump、退出码和崩溃判定 | Phase 04 可审查实际退出与异常证据。自动落盘 dump 不在本次范围。 |
| SetIP、强制返回、数据断点 | 旧研究保留。无当前计划，公开接口能力有新证据或真实需求时再议。 |
| `debug_verify`、WebUI 及 `web_open` | 已移除。历史测试和设计保留。 |
| 完整表达式求值、动态 EnC、Mono | 原远期或排除事项，本次不立项。 |

## 9. 完整性限制

1. 旧 Phase 00.7/03–10 的正文只有 ROADMAP 概括级条目（§2），**无任何专属 spec/计划**；Phase 07 子项分解、Checkpoint/Restore/批量操作/通用批量读取、综合诊断/自动根因分析、查询/过滤/索引/身份关联等措辞在旧文档中无原文，均按「缺失（用户明确列出）」标注，未补写。
2. 旧正文可从 Phase 02-R1 冻结树和本阶段增量 Diff 追溯。可达历史搜索范围见 §2。
3. 检索覆盖工作区 Markdown、历次正式审查目录、冻结树 `567d269`、HEAD `495738e` 与 `git log --all -S`。`.review/work/` 的中间快照抽查其中的路线副本。未提供的会话内草案无法核对。
