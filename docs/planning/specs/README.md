<!-- 职责：索引历次设计和实施当时的状态；不写：当前开发路线。 -->
# 历史设计索引

> 表中的状态记录形成时的设计与实施情况。后续阶段从[正式路线](../../ROADMAP.md)和[全局开发规范](../../development.md)开始。外部 UIA、物理输入、旧截图、WebUI、能力族裁剪等旧设计只供追溯。

| 文档 | 内容 | 状态 |
|---|---|---|
| [四包独立发版](2026-12-17-independent-packages.md) | 宿主及三个 Agent 的版本、复用与审计边界 | 设计记录 |
| `2026-09-05-overview-design.md` | **总览 spec**：五项目全局架构、命名布局、各层设计原则、线程/事件模型、阶段边界 P1-P5、风险与合规 | **已确认**（用户 2026-09-05 review OK） |
| `2026-09-05-p4-webui.md` | **P4 WebUI 细化 spec**：运行形态双模式、页面布局 v1 核心面、文档模型/行映射、技术集成定稿（BB 10.10.0 + 自研 Monaco 互操作 + 宿主 --web 接线） | **历史记录**：Web 已于 2026-10-23 整体移除（`decisions.md` D28），本 spec 仅供追溯 |
| `2026-09-07-r5-async-step.md` | **R5 async 状态机单步体验 spec**（agent 反馈 R5）：状态机帧识别 + step-over/out 自动连步滤帧 + step-into 诚实停住 + `debug_stack` 帧名真名化；参考 dnSpy DbgEngineStepperImpl | **Superseded 不实施**（2026-09-07 评审跳过，决策见 ROADMAP v2 候选） |
| `2026-09-07-r6-line-breakpoint-deferred.md` | **R6 行断点延迟解析登记 spec**（agent 反馈 R6）：SourceLineResolver 迁引擎 + 源行延迟项表 + TrackModule 解析补设（sharpdbg 模型，引擎内闭环）；sourcePath 先行，typeName 排除 | **已完成**（2026-09-07 实施，方案 C；Engine 23/Session 90 全过） |
| `2026-09-08-w1-set-value.md` | **W1 现场改写 spec**（宿主 TODO P1）：`debug_set` 停点改值后继续——对象字段/栈上值类型局部/数组元素/引用置 null + 对象重定向；返回原值回显；ClrDebug 写 API 已查证 | **已实施**（2026-09-09：spike 支持矩阵实测落定 spec §7 → Engine `SetPathValueAsync` + Session `WriteValueParser` + 宿主 `debug_set` 全落地；实施计划 `plans/2026-09-09-w1-set-value.md`） |
| `2026-09-08-v3-timeline.md` | **V3 统一时间线 spec**（宿主 TODO P1）：`debug_timeline` 日志↔事件↔agent 动作按 UTC 归并；事件历史环形缓冲补齐 + 退出码/attach 提示顺手项 | **已立项/冻结**（2026-09-09 用户拍板：500 含 EngineLog+动作入+双轨+顺手项；实施计划 `plans/2026-09-09-v3-timeline.md`） |
| `2026-09-08-db1-sensitive-redaction.md` | **DB1 敏感脱敏 spec**（宿主 TODO P1，参照 DebugMCP secretRedaction）：读值出口按变量名+内容形态双模式脱敏（宿主渲染层，Engine/Session 零改动） | **已实施**（2026-09-10：宿主 `SensitiveValueRedactor` 规则全集 + RenderVariable 递归 / debug_evaluate 标量+children / trace 变量行三出口挂接 + 占位符与计数/单次提示 + DebugTarget Bag 敏感字段 e2e 样本；实施计划 `plans/2026-09-09-db1-sensitive-redaction.md`） |
| `2026-09-08-d1-object-drill.md` | **D1 对象深读 spec**（宿主 TODO P1）：`debug_object` 受控递归下钻对象树（depth/limit/`<cyclic>` 环占位）——原草案单层与 debug_evaluate 重叠，拍板改受控递归 | **已实施**（2026-09-09：拍板受控递归 v1 depth 默认 2 上限 6 → DebugTarget DrillNode/drill 样本 → Engine `ReadObjectAtPathAsync` 受控递归展开器 → 宿主 `debug_object` 工具全落地；实施计划 `plans/2026-09-09-d1-object-drill.md`） |
| `2026-09-08-d2-child-process.md` | **D2 子进程跟随 spec**（宿主 TODO P1）：debug_processes 标注当前会话目标的 .NET 子孙进程链 + 切换引导（Toolhelp 零依赖路径，Engine 零改动） | **已实施**（2026-09-09：Toolhelp 宿主快照助手 `ProcessTreeSnapshot`（kernel32 P/Invoke，单快照全表）+ `debug_processes` 全链标注（子/孙/曾孙父链 + 切换引导 + 单活动会话边界）+ DebugTarget spawn/sleep 样本；另修正 debug_processes 只列实际探测到 CLR 的进程；实施计划 `plans/2026-09-09-d2-child-process.md`） |
| `2026-09-08-db2-named-whitelist.md` | **DB2 按名白名单 spec**（宿主 TODO P2）：debug_variables 加 names 白名单（空=全量、≤50、未知名零值反馈） | **已实施**（2026-09-10：`debug_variables` 增 `names` 参数——宿主渲染层 SplitNames/MatchName 过滤（忽略大小写、slotN/`$exception` 展示名、同名跨作用域、≤50 拒绝、未知名附可用名零值反馈），命中项照常走 DB1 脱敏，Engine/Session 零改动；实施计划 `plans/2026-09-09-db2-named-whitelist.md`） |
| `2026-09-08-v4-copy-guard.md` | **V4 语料护栏 spec**（宿主 TODO P2）：关键文案/行为契约固化为片段断言；新工具强制同批补 V4 | **已实施**（2026-09-10：宿主测试 `AgentCopyGuardTests` 反射读 debug_* 工具 `[Description]` 断言关键引导片段（7 计划对 + W1/V3/D1 补录 4 行）+ `DebugMcpToolsTests` 既有 e2e 补 wait「最近停点」/step「debug_wait」文案断言；Engine/Session/宿主零代码改动，纯测试护栏；实施计划 `plans/2026-09-09-v4-copy-guard.md`） |
| `2026-09-08-u1-ui-automation.md` | **U1 UI 自动化 spec**（宿主 TODO P3）：FlaUI 5.0 + ui_find/ui_invoke(action)/ui_wait/ui_scroll 四件套，无视觉文本清单 + 务实成员反查语义标注，与 debug_* 编排 UI 业务流闭环 | **历史记录**（工具面已被 `2026-09-10-u1a-uia-only-ui-automation.md` 取代；外部 UIA/FlaUI/物理输入又由 D35（2026-12-07）整体移除，WPF/Avalonia 改走进程内 Agent-only） |
| `2026-09-10-u1a-uia-only-ui-automation.md` | **U1A UI 自动化全 UIA 化 spec**（宿主 U1 改版）：弃用一切物理输入（删 `ui_invoke`/`ui_scroll`），改语义动词 `ui_action`（invoke/toggle/select/expand/collapse/focus/scroll/scrollintoview/windowstate）+ `ui_input` + `ui_get` + `ui_wait`（事件化）；不抢前台、必要时仅还原窗口；元素条件缓存+重解析、虚拟化实体化；并入 `debug_verify`（uiAction/uiAssert 步骤；该能力已于 D33 移除） | **历史记录**（2026-09-10 实施；外部 UIA/FlaUI/物理输入已由 D35（2026-12-07）整体移除，WPF/Avalonia 改走进程内 Agent-only；本文保留为当时设计记录） |
| `2026-09-08-v1-verify-loop.md` | **V1 复验闭环 spec**（宿主 TODO P3）：debug_verify 场景文件→重编译(可选,产物自动拿取)→重跑→断言 PASS/FAIL，agent 自证修复 | **已实施后整块移除**（D33，2026-10-24 删除该工具与场景 JSON；原实施记录：宿主 `VerifyScenario`（JSON 模型+中文解析）+ `VerifyBuildRunner`（dotnet build 默认输出 + `-getProperty:TargetPath` 产物自动拿取/排空/超时/文件名校验）+ `VerifyService`（步骤翻译=同进程直调 Session、断言原语、fail-fast、AgentActionLog）+ `debug_verify` 工具；e2e：DebugTarget 纯断点+evaluate+output+state PASS、期望错值/断点永不命中 FAIL、临时 console 工程 build 自动拿产物 PASS/坏工程编译摘要 FAIL/文件名不一致中文；Engine/Session 零改动；SensitiveValueRedactor 移入 Services 共享层（verify 断言输出同受 DB1 脱敏）；实施计划 `plans/2026-09-09-v1-verify-loop.md`） |
| `2026-09-08-w3-data-breakpoint.md` | **W3 数据断点 spec**（宿主 TODO P4）：字段/局部值变化即停；ClrDebug A/B 两路径 + spike 三问 | **已评估 → 降级收尾**（2026-09-10 spike 实测定案：A `CreateBreakpoint()` 恒 E_NOTIMPL、B 无创建端 → 均不可行，按计划 TaskD 转 ROADMAP 零 Engine 代码；spec §2 结论 + 根 README 指引 + ROADMAP 条目 + 宿主 TODO W3=已评估转 ROADMAP；实施计划 `plans/2026-09-09-w3-data-breakpoint.md`） |
| `2026-09-22-screenshot-tool-design.md` | **screenshot 截图工具 spec**（独立工具）：mode=window/screen/region 单工具多模式、WGC 优先+GDI 回退、CallToolResult image 块双轨、PackAsTool hack（spike 实证）、UiSampleApp 测试、Web 冻结不接入 | **历史记录**（2026-09-22 实施；D35（2026-12-07）起 WGC/GDI 与桌面/显示器/外部窗口截图移除，仅保留 Agent 原生窗口/元素截图）；§8 冻结项已由下一条 Superseded（部分） |
| `2026-09-27-screenshot-generalization-design.md` | **screenshot 设计 spec（agent 视觉基座：寻址与坐标模型）**：寻址通用（多显示器/前台/客户区/hwnd/UIA 元素）+ `origin+frameId` 坐标模型 + **库化重构**（`SharpSight.Capture` + `SharpSight.UiAutomation`；Engine 迁出 `Capture/` 去 System.Drawing.Common）+ 两个只读发现工具（`screenshot_displays`/`screenshot_windows`）；解冻旧 spec §8 | **历史记录**（2026-09-27 实施；D35（2026-12-07）起 `SharpSight.Capture`/`SharpSight.UiAutomation` 与桌面/显示器/外部窗口截图移除，仅保留 Agent 原生窗口/元素截图；图像经济与语义桥两条主线已于 2026-09-28 撤销） |
| `2026-10-15-agent-usage-feedback-fixes.md` | **反馈修复 + 能力开关 spec**：P1–P7（冻结态可读栈 / 重复 attach 拒绝+生命周期修复 / `clickPoint` opt-in / index 文案 / `scope`·`depth` / UIA 客户端释放 / 断开 resume）+ §8 能力族开关（四族门控）；计划 `plans/2026-10-15-agent-usage-feedback-fixes.md` | **历史记录**（2026-10-15 实施；UIA/物理输入相关项已由 D35（2026-12-07）取代） |
| `2026-10-20-mcp-tool-surface-design.md` | **工具面重构 spec**：实测驱动的命名规范（角色→唯一参数名）、必填参数归零、工具改名（`call_edges`/`call_sequence`/`search_literals`）、53→42 合并、7 个实测缺陷（D1-D7）修复与分层、零返工验收基线 | **已实施**（2026-10-20：53→42、required 全空、JSON 34 KB；计划 `plans/2026-10-20-mcp-tool-surface.md`） |
| `2026-12-07-runtime-agent-design.md` | 运行时 Agent 的原始设计 | 历史说明：实际边界见[当前架构](../../architecture-current.md) |
| [2026-12-08-startup-hook-design.md](2026-12-08-startup-hook-design.md) | Phase 00.5 自动接入、框架兼容与随宿主分发 | 已实施；后续初始化与程序集复用修订见 D36 |
| [2026-12-08-binding-diagnostics-design.md](2026-12-08-binding-diagnostics-design.md) | Phase 01 绑定、属性值来源、显式更新和属性变化观察 | 公开接口边界见 D37 |

## 2026-09-05 的历史里程碑草案（D7）

下表保留规划形成时的状态。后续完成、撤销和实际去向见[旧规划映射](../roadmap-mapping.md)。

| 阶段 | 主题 | 对应实施计划 |
|---|---|---|
| P1 | 仓库改名与拆分（5 项目骨架 + 反编译代码迁入） | `archive/plans/2026-09-05-p1-rename-and-split.md`（**已完成** ✅ 2026-09-05，已归档） |
| P2 | 动态调试引擎 v1（Engine） | `archive/plans/2026-09-05-p2-engine-v1.md`（**已完成** ✅ 2026-09-05，已归档） |
| P3 | 会话层 + MCP 调试工具面（Session + McpHost） | `archive/plans/2026-09-05-p3-mcp-tools.md`（**已完成** ✅ 2026-09-05，已归档） |
| P4 | WebUI（Web，细节在 P4 前单独细化） | `archive/plans/2026-09-05-p4-1-documentservice.md`（**已完成** ✅，已归档）+ `plans/2026-09-05-p4-2-webui.md`（**进行中**） |
| P5 | 打磨与发布 | 当时尚无专项计划。早期发行结果见[旧规划映射](../roadmap-mapping.md) |
