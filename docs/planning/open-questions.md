<!-- 职责：登记未关闭问题、续办阶段与证据要求，并保留已解决条目的追溯注记；不写：决策正文（移入 decisions.md）与阶段计划正文。 -->
# 开放问题（OPEN QUESTIONS）

> 最新在上。澄清后把「问题+结论」移入 decisions.md。
> 当前**有活跃问题**：见下方「活跃」各条（含续办阶段与证据要求）。历史已解决条目保留在后半部分，仅作追溯；本次已核对其现状与归属并加注，**未取得证据的条目不改判**。

## 活跃（未关闭）

### #21 快速附加与断开的低频原生故障

旧版本压力运行曾出现 `ERROR_INVALID_PARAMETER` 和 `ComObject.Finalize → Marshal.Release` 访问冲突。缺少能够关联具体引用及释放顺序的原始转储，仍须跟踪。若再现，保留运行时和依赖版本、原生转储、附加及断开时序、目标退出状态与泵退出证据，分别核实故障。停态守卫和首次断点修正不能证明终结器故障已消除。

- **Phase 10 复核**　现行生产代码无自研 `ComObject` 类型（全仓 grep 仅 `CompilerGeneratedFilter.cs` 注释提及 `__ComObject` 命名）；唯一的生产 `Marshal.Release` 位于启动回调的 `finally`（`DebugSessionManager.RegisterRuntimeStartup`）。本轮未见新的复现证据，根因仍未知，不据此宣称已修复。

### #17 Phase 04 日志合成、等待语义及 Windows 路径

- **已处置**　Phase 04 的日志格式丢失、按异常文本推断退出、精确 Text 定位修剪空白均已有 Phase 08 实证。被动等待仅支持 `IsEnabled`、`IsVisible`、`IsChecked`、`Text` 和 `Value`。见 `.review/phase-08-architecture-reconstruction/FINDINGS_RESOLUTION.md` §8.5–8.8。
- **Windows 深路径**　Phase 04 同一源码 ZIP 在深目录可找到 WPF 夹具文件，但 `Process.Start` 对 264 字符的路径报找不到指定文件。宿主 41 项、WPF 90 项失败，短路径复验通过。后续核对夹具路径及发布安装路径，逐项核实其它启动失败的原因。原件见 `.review/phase-04-runtime-diagnostics/TEST_REPORT.md`。
- **Phase 08** 实测格式说明、有界原始参数、类型化连接错误及原生标量比较。被动 Wait 保留五种属性。深路径实测同一 apphost 的 264 字符路径返回 Win32 错误 2，扩展前缀返回 206，短联接可用。安装路径验证已随 #10 关闭（Phase 09 隔离安装在短路径根下取得证据）；深路径启动失败本身无代码处置，仍属本条登记的已知技术限制，不宣称已修复。[开发规范](../development.md#工程与验证)
- **已知技术限制（Phase 10 复核）**　深路径部分不是待修复的代码缺陷单，而是 Windows 路径长度限制：同一产物短路径可用、264 字符路径启动失败，当前无代码层面的处置承诺，夹具与安装验证沿用短路径纪律。本条保留活跃仅为登记该限制；前半段日志/等待语义已处置，不重开。

### #16 Phase 03-R1 进程相关回归波动

Session 首跑的 `DebugActiveProcess` 返回 `0x8007001F`。宿主首跑的一项 CLR 子进程发现和三项 Avalonia 夹具退出检查失败。隔离复跑均通过，触发条件和共同根因待证。原件见 `.review/phase-03-r1-ui-diagnostics/TEST_REPORT.md` 及其链接。后续结合调试进程发现、退出及 Agent 清理证据复核。

### #14 Phase 03-R1 证据边界补记

- 三个支持版本中的 Avalonia `StyledElement.get_Name` 均为 `Virtual=True`、`Final=True`，派生类型不能 override。Phase 03-R1 当时的 Name 脱敏处理已随 Phase 08 移除，现行披露边界见已关闭的 #19（历史段）。
- `StyleInclude.Children` 为空时加载状态未知。Phase 04 已更正缺口文案，仍报告该公开范围的观察缺口。
- R1 通过真实 `DynamicResource` Setter 及延迟工厂正控证明未激活夹具的被动读取行为。已经生效的动态资源首次求值属于该证据范围之外。
- **Phase 10 复核**　基线独立审查确认无 Name 脱敏回潮、无私有 API 回潮，现行截图仍为 Agent 原生 `index+frameId` 同一快照；`StyleInclude.Children` 为空时的观察缺口、已生效动态资源首次求值在证据范围之外的边界维持登记，不升级为现行缺陷结论。

旧截图黑盒报告中的元素序号差异、无桌面 GDI 回退和光标绘制属于已移除的外部截图实现。当前 Agent 截图按 `index+frameId` 使用同一快照，无帧号按名称实时查找，分别见 `ResolveElementFromSnapshot`、`ResolveElementLiveAsync` 及 `ScreenshotToolTests`。未将旧现象认定为当前缺陷。现行截图发现时序与双框架零干扰继续使用下列证据项跟踪。

### #12 WPF/Avalonia 零干扰（Phase 00.7 取得有效证据，Phase 10 复审）
- **问题**：冻结树宿主 UI 分片两条零打扰断言（WPF 与 Avalonia 各一）被跳过——本机检测到外部桌面活动，本轮未取得「前台窗口与鼠标位置均不受干扰」的证据。
- **证据（继承）**：`.review/phase-02-r1-viewmodel/TEST_REPORT.md`「失败、重跑及环境限制」段与 `logs/final/host-ui-agent.log`（发现 204 / 通过 202 / 失败 0 / 跳过 2）。
- **Phase 00.7 证据**：两框架 `FullLoop_NoForegroundOrCursorChange` 独立运行通过。真实桌面采样及环境性首跑、复跑原件见 `.review/phase-00-7-reliable-ui-interaction/INPUT_INTERFERENCE_VALIDATION.md`。**Phase 10** 独立复审有效证据及采样边界。
- **Phase 10 复核**　基线独立审查仅确认代码面无物理输入（静态护栏通过）这一必要条件，未复核 Phase 00.7 原件、未复跑桌面采样；据此尚不能关闭，保留活跃直至取得 Phase 10 对 Phase 00.7 有效证据的复核或 QA 桌面采样复跑证据。

### #8 Phase 02-R1 原件其余已知限制（继承，证据与语义边界）
以下限制**不随修复消失**，逐条独立可读的正文见本地归档 `.review/phase-roadmap-rebaseline/KNOWN_ISSUES.md`（继承证据：`.review/phase-02-r1-viewmodel/KNOWN_ISSUES.md`、`FINDINGS_RESOLUTION.md`、`COMMAND_TARGET_LIFECYCLE.md`）：
- **`UIElement3D` 与从未显示的窗口无独立 IPC 夹具**：WPF 路由验收含 `ContentElement`，两类目标未单独覆盖。
- **Engine 断开失败与截图 Agent 发现失败的确切触发原因未定**（R1-11）：最终树同名用例通过，触发条件仍未知。
- **同根瞬态不可证、检查点之间不保证**：附着判定只比较当前根引用相等，无根代次历史；两个检查点之间发生并恢复的变化没有历史保证，不声称检测历史瞬态。
- **未知值与不支持操作的边界**　`Unknown` 值来源、`TargetUnsupported` 不回退键盘焦点及实时分页的证据范围见 Phase 02/R1 原件。敏感标记与耗尽后的保守脱敏仅属历史行为，现行规则见已关闭的 #19（历史段）。
- **Avalonia 侧部分正例无独立红原件**（R1-03/R1-04，实现先行或首跑即绿）：红证据缺失已登记、不补造；WPF 验收批次提供直接红。
- **`ui_action` 的业务回调与截止**：Phase 00.7 已让定位和动作共享截止，执行前仍由 Dispatcher 复核；进入应用 `CanExecute` 或其它回调后，超时只停止等待。票据路径另有 `Execute` 前置核验。Phase 08 复核统一执行设施中的阶段口径。
- **续办与要求**：不单独立项；随相关阶段与 Phase 10 最终审查核对证据边界，**关闭需新证据**（新增夹具、触发原因复现或阶段批准的契约）。

## 历史已解决（保留追溯）

### #20 Phase 08 SDK 2.4.1 统一与合同验收（Phase 10 关闭）

Phase 10 已关闭。关闭条件为 Phase 08 真实 AI 调试任务前后对照、工具描述与默认值合同（#11）及 Phase 10 独立复审，并核对四处版本一致。依据：宿主 `DotNetDebuggerMcp.csproj:43`、`DotNetDebuggerMcp.Client.csproj:12`、宿主测试项目 `DotNetDebuggerMcp.Tests.csproj:14` 与独立合同宿主 `tests/Fixtures/SdkContractHost/SdkContractHost.csproj:16` 均为 `ModelContextProtocol` 2.4.1（基线独立审查逐项实查）；`SdkContractTests` 经真实 stdio 覆盖必填/可选 schema、原生类型、可空与显式 null、`structuredContent`/`outputSchema`、`IsError` 以及取消令牌传播；Phase 08 实证（OpenCode 2.5.1 模型回显原生类型、显式 null 和原样空白并查询结构化原件）与 #11 合同证据见原条及下方 #11。不同客户端的结果形态和工具发现仍须随 SDK 升级复验，此为升级时的已知复验项，不重开本条。

### #19 Phase 08 应用数据自动脱敏移除后的回归与披露（Phase 10 关闭）

Phase 10 已关闭（代码与披露面）。方向已定稿：删除被调试应用数据的通用自动脱敏，保留可观察原值与结构化证据，只保留 MCP 自身凭证的轻量保护。依据：Phase 08 实证宿主通用替换、对象敏感标记及框架密码控件树特例已移除；Phase 10 基线独立审查 grep 确认无通用自动脱敏残留（仅移除记录注释），凭证保护仅发现文件 token 握手与管道当前用户 ACL，符合已定方向。调试数据可能被 AI 客户端发送远程模型的披露文本继续保留在[用户说明](../README.md#核心约定)与[当前架构](../architecture-current.md)，不因本条关闭而移除。

### #18 Phase 08 公共基础设施与暴露层落地核对（Phase 10 关闭）

Phase 10 已关闭。关闭条件为 Phase 08 验收（真实 stdio/OpenCode 调用与真实 AI 任务）及 Phase 10 复审，不以源码存在或单元测试夹具替代端到端证据。依据：Phase 08 使用 IPC v7，两版 stdio 已验证运行时历史查询、稳定翻页与宿主重启，真实模型实际取得结构化原件；Phase 10 基线独立审查逐项确认 stdio 唯一传输、全部 `[McpServerToolType]` 统一注册（服务端能力族开关、工具注册过滤与按族握手已移除），`RuntimeHistory`、按文件指纹失效的缓存键、`PageSpec`/`CursorPage` 分页基元、`Results.AgentFailure` 与宿主退出资源释放均已落地。关联项 #11、#13、#15 的独立处置证据见下；深路径问题保留在活跃段 #17（安装路径验证已随 #10 关闭），原生释放问题单列 #21。

### #10 宿主包与 StartupHook 分发无字节证据（继承 P2-04，Phase 10 关闭）

Phase 10 已关闭，证据取得于 Phase 09。原关闭条件：对实际打包产物隔离安装与消费，验证宿主包、Startup Hook 与原生依赖的内容、版本及字节证据，不以源码布局推断。依据：Phase 09 对实际打包产物验证，矩阵十格（WPF .NET 8/10 与 Avalonia 11.3.0/12.0.0/12.2.1，× 两类接入）逐格记录加载程序集哈希并与收据规则一致，宿主包内 `agents/` 三载荷与各自 Agent 包条目同哈希（Phase 09 交付记录 `AGENT_NUGET_VALIDATION.md`、`logs/m10-04-audit.log`）；宿主内嵌三 Agent 程序集与独立包字节一致经 Phase 10 基线独立审查独立复算确认。StartupHook 随宿主包分发、无独立包，其证据为宿主包条目哈希与隔离安装 Hook 矩阵消费验证。Phase 10 起 CI `Audit packages` 步持续门禁：四包数量与期望文件名、nuspec 的 `repository commit`、宿主必备条目（含 `agents/` 三载荷）及三组载荷 SHA-256 与独立包一致，任一失败中止发布。

### #9 夹具回退路径陈旧（继承 R1-08，Phase 10 关闭）

Phase 10 已关闭。原问题为未设 `SHARPSIGHT_BINDING_FIXTURES` 时回退到 git 忽略的旧产物、同一测试类红绿分叉的环境陷阱。依据：Phase 03 处置后两套 `RuntimeObjectTests` 在进程启动之前经 `BindingFixtureProvenance` 核对来源收据及产物哈希（现行实现 `tests/SharpSight.Agent.Wpf.Tests/WpfRuntimeObjectTests.cs`、`tests/DotNetDebuggerMcp.Tests/AvaloniaRuntimeObjectTests.cs` 的 `RequireVerifiedExe` 调用），缺收据的回退路径启动前显式失败，源指纹、无收据及字节变更的验证原件见本地 `.review/phase-03-ui-diagnostics/logs/fixture-provenance-*`；Phase 10 基线独立审查确认该核验在位。回退路径本身保留（当前源码重建后可继续运行），但静默红绿分叉已显式化，故关闭。当前操作见[全局开发规范](../development.md#工程与验证)。

### #15 WPF Grid 不可读轨道的索引语义

Phase 08 已关闭。派生轨道能触发旧实现的精确类型过滤并导致后续条目改位。两版 WPF 回归覆盖从基类非虚 Getter 按原序读取派生轨道与应用同名隐藏成员。

### #13 属性观察取消与释放竞态（Phase 04 已专项关闭；Phase 08 复验）

Phase 02-R1 的 `CancelledSameKeyRetryWaitLeavesNoZombieSlotAfterRecovery` 曾在 `StartCount` 预期 1、实际 2 失败。Phase 04 通过真实管道中继复现取消传播落后导致的同键迟到重建。`StartCount=2`、`ReleaseCount=2`、`ActiveCount=0`、`PeakActiveCount=1` 表明两次串行订阅均已释放。取消回执与名额所有权见 [D42](decisions.md#d42--属性观察取消回执与退订所有权分离)。红绿、长请求 IPC 和 15 轮专项压测见 `.review/phase-04-runtime-diagnostics/OBSERVATION_RACE_ANALYSIS.md`。Phase 08 在 v7 管道上执行十轮绑定取消、三轮服务器取消及按方法专项。真实暂停队列回归见 `R2F08ClrQueueTests`。

### #11 工具描述与默认值合同不完整（继承 P2-03）

Phase 02-R1 的 `AgentCopyGuardTests` 仅核对命令语义片段（`.review/phase-02-r1-viewmodel/FINDINGS_RESOLUTION.md` R1-06、R1-09）。Phase 08 已关闭，`ToolSurfaceContractTests` 通过真实 `tools/list` 核对完整工具描述、参数说明、必填项、默认值与输出 Schema。注入上下文不属于公开参数。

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
