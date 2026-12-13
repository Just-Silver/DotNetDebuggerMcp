<!-- 职责：登记未关闭问题、续办阶段与证据要求，并保留已解决条目的追溯注记；不写：决策正文（移入 decisions.md）与阶段计划正文。 -->
# 开放问题（OPEN QUESTIONS）

> 最新在上。澄清后把「问题+结论」移入 decisions.md。
> 当前**有活跃问题**：见下方「活跃」各条（含续办阶段与证据要求）。历史已解决条目保留在后半部分，仅作追溯；本次已核对其现状与归属并加注，**未取得证据的条目不改判**。

## 活跃（未关闭）

### #20 Phase 08 SDK 2.4.1 统一与合同验收

- **源码现状**：宿主、`DotNetDebuggerMcp.Client` 与宿主测试项目均已引用 `ModelContextProtocol` 2.4.1；独立合同宿主 `tests/Fixtures/SdkContractHost` 使用同版本。`SdkContractTests` 经真实 stdio 覆盖必填/可选 schema、原生类型、可空与显式 null、`structuredContent`/`outputSchema`、`IsError` 以及取消令牌传播。
- **Phase 08 实证**　OpenCode 2.5.1 模型实际回显原生类型、显式 null 和原样空白，并查询产品历史的结构化原件。直接 stdio 另验证缺参和取消。不同客户端的结果形态和工具发现需随 SDK 升级复验。
- **关闭要求**：Phase 08 的真实 AI 调试任务前后对照、工具描述与默认值合同（#11）及 Phase 10 独立复审。升级 SDK 时须同时核对宿主、Client、测试与合同宿主版本一致。

### #19 Phase 08 应用数据自动脱敏移除后的回归与披露

- **方向（已定）**：删除被调试应用数据的通用自动脱敏，保留可观察原值与原始结构化证据；属性名、控件名、AutomationId、`PasswordChar` 和数据类型不再决定隐藏或替换。只保留 MCP 自身凭证的轻量保护（发现文件 token 仅用于握手、管道当前用户 ACL）。
- **Phase 08 实证**　宿主通用替换、对象敏感标记及框架密码控件树特例已移除。真实框架验证树、显式读值与绑定路径，CLR 按名筛选只限制根变量范围。独立审查核对传输凭证和 Getter 执行边界。[现行架构](../architecture-current.md)

### #18 Phase 08 公共基础设施与暴露层落地核对

- **源码现状**：stdout/stderr 隔离下仅使用 stdio 传输；服务端能力族开关、工具注册过滤与按族握手已移除，全部 `[McpServerToolType]` 统一注册；运行时证据历史 `RuntimeHistory`、按文件指纹失效的缓存键、`PageSpec`/`CursorPage` 分页基元、`Results.AgentFailure` 与宿主退出资源释放均已落地。
- **Phase 08** 使用 IPC v7。两版 stdio 已验证运行时历史查询、稳定翻页与宿主重启；真实模型实际取得结构化原件。最终源码版本与独立验收的对应关系见阶段审查包。
- **关联开放项**：#11 工具描述与默认值合同、#13 取消与槽位释放复验、#15 Grid 轨道索引语义、#17 日志/等待语义仍在活跃列表，不能因基础设施落地而视为关闭。
- **关闭要求**：Phase 08 验收（真实 stdio/OpenCode 调用与真实 AI 任务）及 Phase 10 复审；不以源码存在或单元测试夹具替代端到端证据。

### #17 Phase 04 日志合成、等待语义及 Windows 路径

- **日志文本**　`AgentRuntimeLogText.Format` 解析占位符，`SafeScalar` 未保留 `F2`、`X`、`P0` 等格式说明，单字符串参数还有 256 字符截断。Phase 08 统一 Formatting、Pagination 和 RuntimeHistory 时检查原始结构化数据保留及文本合成。
- **等待连接错误**　`UiConditionWait.IsTargetUnreachable` 依赖中文异常文本分类。进程仍存活时，连续三次连接失败也可能得出 `TargetGone`。Phase 08 使用类型化错误区分暂时不可达和已证实的目标失效。
- **精确 Text 定位**　`UiWaitSpec.Create` 对 Text 选择器执行 `Trim`。Phase 08 验证原生参数契约后，区分未传、`null`、空字符串及首尾空白，恢复真正的全等匹配。
- **等待属性**　当前限 `IsEnabled`、`IsVisible`、`IsChecked`、`Text` 和 `Value`。Phase 08 研究复用属性读取能力，避免高频隐式执行应用 Getter。
- **Windows 深路径**　Phase 04 同一源码 ZIP 在深目录可找到 WPF 夹具文件，但 `Process.Start` 对 264 字符的路径报找不到指定文件。宿主 41 项、WPF 90 项失败，短路径复验通过。后续核对夹具路径及发布安装路径，逐项核实其它启动失败的原因。原件见 `.review/phase-04-runtime-diagnostics/TEST_REPORT.md`。
- **Phase 08** 实测格式说明、有界原始参数、类型化连接错误及原生标量比较。被动 Wait 保留五种属性。深路径实测同一 apphost 的 264 字符路径返回 Win32 错误 2，扩展前缀返回 206，短联接可用。安装路径验证仍归 #10。[开发规范](../development.md#工程与验证)

### #16 Phase 03-R1 进程相关回归波动

Session 首跑的 `DebugActiveProcess` 返回 `0x8007001F`。宿主首跑的一项 CLR 子进程发现和三项 Avalonia 夹具退出检查失败。隔离复跑均通过，触发条件和共同根因待证。原件见 `.review/phase-03-r1-ui-diagnostics/TEST_REPORT.md` 及其链接。后续结合调试进程发现、退出及 Agent 清理证据复核。

### #15 WPF Grid 不可读轨道的索引语义

Phase 08 已关闭。派生轨道能触发旧实现的精确类型过滤并导致后续条目改位。两版 WPF 回归覆盖从基类非虚 Getter 按原序读取派生轨道与应用同名隐藏成员。

### #14 Phase 03-R1 证据边界补记

- 三个支持版本中的 Avalonia `StyledElement.get_Name` 均为 `Virtual=True`、`Final=True`，派生类型不能 override。R1 修复的是敏感框架 Name 被非敏感 Automation Name 覆盖的脱敏缺陷。
- `StyleInclude.Children` 为空时加载状态未知。Phase 04 已更正缺口文案，仍报告该公开范围的观察缺口。
- R1 通过真实 `DynamicResource` Setter 及延迟工厂正控证明未激活夹具的被动读取行为。已经生效的动态资源首次求值属于该证据范围之外。

旧截图黑盒报告中的元素序号差异、无桌面 GDI 回退和光标绘制属于已移除的外部截图实现。当前 Agent 截图按 `index+frameId` 使用同一快照，无帧号按名称实时查找，分别见 `ResolveElementFromSnapshot`、`ResolveElementLiveAsync` 及 `ScreenshotToolTests`。未将旧现象认定为当前缺陷。现行截图发现时序与双框架零干扰继续使用下列证据项跟踪。

### #13 属性观察取消与释放竞态（Phase 04 已专项关闭；Phase 08 复验）
- **继承症状**：Phase 02-R1 的 `CancelledSameKeyRetryWaitLeavesNoZombieSlotAfterRecovery` 曾在 `StartCount` 预期 1、实际 2 失败。本轮用真实管道中继隔离客户端取消与 Agent 端断开，重现了取消未被服务端确认时，同 Key 重试在旧退订完成后仍可能继续并建立新订阅。
- **Phase 04 结论**：受控真实管道红测确认取消传播落后时可能迟到重建。旧复现为 `StartCount=2`、`ReleaseCount=2`、`ActiveCount=0`、`PeakActiveCount=1`，证实两次串行订阅都释放了。取消回执与名额所有权见 [D42](decisions.md#d42--属性观察取消回执与退订所有权分离)。红绿、长请求 IPC 和 15 轮专项压测见 `.review/phase-04-runtime-diagnostics/OBSERVATION_RACE_ANALYSIS.md`。
- **Phase 08 复验**　在 v7 管道上执行十轮绑定取消、三轮服务器取消及按方法专项。请求停止、Dispatcher 退订和同键槽位复用分别判断。真实暂停队列回归见 `R2F08ClrQueueTests`。

### #12 WPF/Avalonia 零干扰（Phase 00.7 取得有效证据，Phase 10 复审）
- **问题**：冻结树宿主 UI 分片两条零打扰断言（WPF 与 Avalonia 各一）被跳过——本机检测到外部桌面活动，本轮未取得「前台窗口与鼠标位置均不受干扰」的证据。
- **证据（继承）**：`.review/phase-02-r1-viewmodel/TEST_REPORT.md`「失败、重跑及环境限制」段与 `logs/final/host-ui-agent.log`（发现 204 / 通过 202 / 失败 0 / 跳过 2）。
- **Phase 00.7 证据**：两框架 `FullLoop_NoForegroundOrCursorChange` 独立运行通过。真实桌面采样及环境性首跑、复跑原件见 `.review/phase-00-7-reliable-ui-interaction/INPUT_INTERFERENCE_VALIDATION.md`。**Phase 10** 独立复审有效证据及采样边界。

### #11 工具描述与默认值合同不完整（继承 P2-03）
- **问题**：工具面快照不锁默认值与描述正文——`[Description]` 全文与参数默认取值没有合同测试，改文案/默认值可能静默失效。
- **证据（继承）**：Phase 02 开放项 P2-03；R1 已把命令语义合同片段纳入 `AgentCopyGuardTests` 反射语料（`.review/phase-02-r1-viewmodel/FINDINGS_RESOLUTION.md` R1-06、R1-09），**完整描述正文仍无合同测试，判定为部分缓解、仍开放**。
- **Phase 08 已关闭**　`ToolSurfaceContractTests` 通过真实 `tools/list` 核对完整工具描述、参数说明、必填项、默认值与输出 Schema。注入上下文不属于公开参数。

### #10 宿主包与 StartupHook 分发无字节证据（继承 P2-04）
- **问题**：宿主 nupkg 实际内容（含 `agents/` 载荷）与 Startup Hook 分发布局没有逐字节验证证据；`DotNetDebuggerMcp.csproj` 的 `AgentPayload` 只证明构建/发布输出布局（见[当前架构](../architecture-current.md#实际包路径与运行时文件)）。
- **证据（继承）**：Phase 02 开放项 P2-04；R1 范围确认维持现状、未新增字节证据（`.review/phase-02-r1-viewmodel/FINDINGS_RESOLUTION.md` R1-09）。R1 验证链只 pack 并逐字节消费了三个 `SharpSight.Agent.*` 包。
- **续办阶段与要求**：**Phase 09**——对实际打包产物隔离安装与消费，验证宿主包、Startup Hook 与原生依赖的内容、版本及字节证据。关闭需打包产物级证据，不以源码布局推断。

### #9 夹具回退路径陈旧（继承 R1-08，Phase 03 增加来源校验）
- **问题**：`AvaloniaRuntimeObjectTests`/`WpfRuntimeObjectTests` 未设 `SHARPSIGHT_BINDING_FIXTURES` 时回退 `tests/TestData/BindingDiagnostics`（git 忽略的旧产物），缺 R1 新探针控件即 `未找到 AutoId=…` 超时失败；同一测试类在正确夹具与回退夹具下红绿分叉，回退路径本身仍是环境陷阱。
- **证据（继承）**：`.review/phase-02-r1-viewmodel/FINDINGS_RESOLUTION.md` R1-08、`KNOWN_ISSUES.md`（`avalonia-dev-green.log` 文件名含 green 实为 42/15 失败，核对以内容为准）。
- **Phase 03 处置**：两套 `RuntimeObjectTests` 在进程启动之前核对来源收据及产物哈希。缺收据的回退路径会立即失败，当前源码重建后可继续运行。源指纹、无收据及字节变更的验证原件见本地 `.review/phase-03-ui-diagnostics/logs/fixture-provenance-*`。继承的其它 Binding 回归使用统一的当前构建路径执行。当前操作见[全局开发规范](../development.md#工程与验证)。

### #8 Phase 02-R1 原件其余已知限制（继承，证据与语义边界）
以下限制**不随修复消失**，逐条独立可读的正文见本地归档 `.review/phase-roadmap-rebaseline/KNOWN_ISSUES.md`（继承证据：`.review/phase-02-r1-viewmodel/KNOWN_ISSUES.md`、`FINDINGS_RESOLUTION.md`、`COMMAND_TARGET_LIFECYCLE.md`）：
- **`UIElement3D` 与从未显示的窗口无独立 IPC 夹具**：WPF 路由验收含 `ContentElement`，两类目标未单独覆盖。
- **Engine 断开失败与截图 Agent 发现失败的确切触发原因未定**（R1-11）：最终树同名用例通过，触发条件仍未知。
- **同根瞬态不可证、检查点之间不保证**：附着判定只比较当前根引用相等，无根代次历史；两个检查点之间发生并恢复的变化没有历史保证，不声称检测历史瞬态。
- **未知值与不支持操作的边界**：`Unknown` 值来源、`TargetUnsupported` 不回退键盘焦点、敏感标记耗尽后保守脱敏、分页为实时读数等公开边界维持在 Phase 02/R1 交付正文内。
- **Avalonia 侧部分正例无独立红原件**（R1-03/R1-04，实现先行或首跑即绿）：红证据缺失已登记、不补造；WPF 验收批次提供直接红。
- **`ui_action` 的业务回调与截止**：Phase 00.7 已让定位和动作共享截止，执行前仍由 Dispatcher 复核；进入应用 `CanExecute` 或其它回调后，超时只停止等待。票据路径另有 `Execute` 前置核验。Phase 08 复核统一执行设施中的阶段口径。
- **续办与要求**：不单独立项；随相关阶段与 Phase 10 最终审查核对证据边界，**关闭需新证据**（新增夹具、触发原因复现或阶段批准的契约）。

## 历史已解决（保留追溯）

> 以下条目在形成时已解决并有 D# 结论；2026-12-09 逐条核对现状与归属，仅加注、不改判。

## #7 P4-2 Web 监视器树/联动待办（已解决 2026-09-06）
- **现状核对（2026-12-09）**：本条全部内容属已移除的 Web 可视化——**Web 已于 2026-10-23 整体移除**（[D28](decisions.md#d28--web-可视化从冻结改为完全移除用户-2026-10-23)），涉及组件与文件已不在仓库，条目仅作历史记录。
- **TypeTree 树组件**：
  - 已改数据驱动全量 Items（无懒加载时序坑）；`style="height:100%"` 官方写法（EnableKeyboard 示例范式）。
  - ~~① ② 虚拟滚动下编程式选中深层节点滚动不到位~~（**已解决 2026-09-06**）：BB 源码实锤根因——`SetActiveItem` 的 scroll js 在 `OnAfterRenderAsync` 跑一次 `querySelector(".tree-content.active")`，而 `<Virtualize>` **异步**渲染可视区行，active 行尚未进 DOM 必然找空。按预案放弃 `IsVirtualize`（非虚拟同步渲染全部展开行，scroll 必中；DOM 量按 IsExpand 链可控，默认全收缩极小）。停点跟随与刷新恢复两条路径浏览器实测均滚动到位。
  - 已用机制：OnReady 回调（TypeTree 首渲后通知宿主）+ SelectTypeAsync 等 `_ready` TCS + pending 渲染后补选中。
- **首页默认直达**：WebHostBootstrap 拉浏览器带 `/debugger`（RunWithBrowserAsync `{url}/debugger`），首页保留说明入口。
- **已修复（2026-09-06，浏览器实测通过）**：
  - ~~断点红点未在 Monaco 显示~~：Engine/Session 新增 `GetBreakpointsAsync`（经命令泵读快照），Web 侧 `ApplyDecorationsAsync` 统一渲染 断点红点 + 停点当前行（断点 IL→行映射，签名变化才重推装饰）。
  - ~~刷新后代码编辑器内容丢失~~：`DocumentStore` 改 DI 单例（跨电路存活）+ `LastView` 记录最近查看；`OnTreeReady` 恢复优先级 agent 快照 > LastView（注意空快照 Revision=0 会吞 else 分支，已按「快照无内容再落 LastView」实现）。
  - ~~`JSDisconnectedException` 刷日志~~：CodeViewer.razor 互操作边界统一吞 `JSDisconnectedException`/`ObjectDisposedException`（官方指引），其它异常照常上抛。
  - **实测追加修复（第 4 个 bug）**：Monaco `create` 在 `monaco` 全局未就绪时静默返回且永不重试（AMD editor.main.js 异步初始化晚于 script 标签），编辑器永久空白、装饰/内容全失效——桥改为轮询重试创建 + `setValue` 先到时暂存文本建后回放。
  - ~~停点跟随要求 agent 恰在看命中模块~~：Engine 新增 `GetModulePathAsync`（模块短名→全路径），Web 停点无条件跟随（跨模块时 `FindTypeByToken` 由 token 解析类型整页切换）。
  - ~~类型树与 Monaco 单向联动~~：双向联动落地——编辑器光标行经 `DocumentStore.FindMethodTokenAtLine`（方法行区间映射）联动树选中；仅派发**用户交互后**的光标事件（`onMouseDown/onKeyDown` 置粘性标记；`hasTextFocus` 门禁实测误伤点击已弃），setValue 程序性光标移动由桥侧抑制一次。
- **agent 动作事件时序**：Blazor Server 页面未开/电路未建立时 AgentView.Changed 无订阅者事件丢失；页面晚开靠 OnReady 补同步 AgentView.Snapshot。冷启动空树（产品：无 agent 动作不预加载）。
- **已解决（2026-09-06）**：`web_open` 幂等工具落地（`WebHostBootstrap.EnsureStartedAsync` 单例启动，`--web` 与 web_open 收敛同一入口），MCP server 默认去 `--web`；P4-2 计划归档 `archive/plans/`、规划 README 状态行更新。分支澄清：实际工作全在 `master`，规划所写 `feature/p4-monitor` 系笔误（已在归档注记说明）。收尾计划见 `plans/2026-09-06-p4-closeout-web-open.md`。

## #6 WebUI 代码视图与推送通道（已解决 2026-09-05）
- 已解决，见 decisions D4：Monaco 作 Blazor 互操作组件、推送走 Blazor Server SignalR 电路、无 React/Vite/SSE。残留（面板 BB 组件分工、事件→Blazor 刷新机制）已并入 P4 spec，不再单列。
- **现状核对（2026-12-09）**：Web 已随 [D28](decisions.md#d28--web-可视化从冻结改为完全移除用户-2026-10-23) 整体移除，仅作历史记录。

## #4 WebUI 技术栈方向（已解决 2026-09-05）
- 已解决，见 decisions D4 定稿：Blazor Server + BootstrapBlazor + Monaco 互操作。
- **现状核对（2026-12-09）**：Web 已随 [D28](decisions.md#d28--web-可视化从冻结改为完全移除用户-2026-10-23) 整体移除，仅作历史记录。

## #5 子项目库名与项目拆分（已解决 2026-09-05）
- 已解决，见 decisions D6/D8：5 项目拆分（Decompiler/Engine/Session/Web/McpHost exe，进程合一）；Client 端到端落地为 `src/DotNetDebuggerMcp.Client/`。
- **现状核对（2026-12-09）**：Web 项目已随 [D28](decisions.md#d28--web-可视化从冻结改为完全移除用户-2026-10-23) 移除，其后新增 `SharpSight.Agent.*` 项目；现行拆分以根 `AGENTS.md` 项目地图与[当前架构](../architecture-current.md#项目与依赖层次)为准。

## #2 命名决策（已解决 2026-09-05）
- 已解决，见 decisions D6：主项目/仓库名 **DotNet-Debugger-MCP**（01-vision §7 已更新）。

## #1 动态调试引擎实现路线（已解决 2026-09-05）
- 已解决，见 decisions D3/D5：ClrDebug(MIT) + DbgShim(MIT) + 自研引擎，v1 最小闭环（实现细节与 spike 见 archive/plans/2026-09-05-p2-engine-v1.md）。
- **现状核对（2026-12-09）**：引擎仍为 ClrDebug + DbgShim 自研路线，与根 `AGENTS.md` 约束一致。

## #0 大重构先建分支 + 计划持久化（已解决 2026-09-05）
- 已解决：分支 `plan/dynamic-debugging-and-rename`；`docs/planning/` 多文件拆分 + git 提交。
