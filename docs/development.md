<!-- 职责：维护跨项目开发原则、真实副作用边界和开发验证入口；不写：阶段任务或冻结架构细节。 -->
# 全局开发规范

## 破坏性更新

后续全部阶段适用。历史设计、接口、参数、返回结构、配置、协议、内部架构和开发规范均可替换。可复用满足新设计的现有实现。禁止为旧产品或中间版本维护兼容层、别名、过渡接口、双重实现、废弃备用路径、历史配置迁移、旧 IPC 转换，以及为已取消功能保留的空接口或基础设施。框架公开支持范围和标准 MCP 互操作性仍是产品要求。

## 产品职责

DotNetDebuggerMcp 是面向 AI 开发者的 .NET 开发调试工具。MCP 采集真实静态及运行时信息，提供完整可靠的交互，执行确定性的查询、过滤、聚合、身份核验和数据处理，并准确报告执行事实与不确定性。AI 负责推理分析、判断故障根因、作出开发决策、修改代码、编排业务流程及判断测试目标和结果。综合诊断、自动根因分析和自动业务决策系统不在产品范围。

## 支持范围与证据

- UI 仅支持 WPF 和 Avalonia，通过进程内 Agent 使用框架公开 API。不得以私有接口绕过公开能力边界。外部 UIA、FlaUI、RDP Child Session、旧 `SharpSight.UiAutomation`、旧截图路径及物理输入抢占已退出产品范围。CLR 调试和反编译可独立运行。
- 用可证实的目标身份、执行入口和观察结果表达事实。没有等价语义就返回边界或不支持。未知结果时须先独立核验实际状态，不擅自重试副作用操作。按名读取、主动 Getter、`CanExecute`、绑定更新和事件派发均需核对实际副作用边界。
- 诊断数据只进入有界内存。显式截图导出、开发测试日志、审查材料和必要 Agent 发现文件是不同用途的现有例外。应用自身日志存储由应用决定。运行时证据历史的目标生命周期详见[目标架构](architecture-target.md#runtimehistory)，现行实现见[当前架构](architecture-current.md#运行时证据历史runtimehistory)；实例内 Binding 历史见[绑定诊断](runtime-binding-diagnostics.md)。
- **不提供被调试应用数据的通用自动脱敏**。属性名、控件名、AutomationId、`PasswordChar` 与数据类型都不作为隐藏或替换值的依据；调试工具返回当时可观察的原值和原始结构化证据。只保留 MCP 自身凭证的轻量保护（Agent 发现文件 token 仅用于握手、命名管道使用当前用户 ACL）。使用者需自行判断调试数据是否敏感，AI 客户端可能把结果发送给远程模型；该披露须在用户文档中保持可见。
- **MCP 只使用 stdio**，不建设 HTTP、SSE 或多传输适配；全部正常能力统一注册，服务端不保留能力族开关或工具注册过滤。客户端渐进发现（如 Code Mode）是独立问题，不能替代运行环境、目标能力和操作授权的逐次核验。
- **CLI 与 Agent 分离**。CLI 只复用反编译、元数据与 Session/Engine，不加载 MCP 工具层，也不调用进程内 Agent；`-dbg` 是独立的一次性调试驱动。进程内 Agent 只服务于 MCP 的 `ui_*`、`screenshot`、`ui_launch` 与 Startup Hook 启动路径。

## 参考源码研究

从仓库根目录的相对路径 `../ReferenceSources/` 查阅实际清单，先核对路径、版本、提交和许可证。重要判断查具体源码、实现方法与测试；用框架内部代码理解公开 API 的能力边界，产品调用仅用公开 API。源码只读，排除于产品构建、运行及发布包之外。直接复用前核对适用许可证和义务，范围由本项目路线决定。[参考源码清单](planning/reference-sources.md)

## 工程与验证

提交与交付按[Git 里程碑](../AGENTS.md#git-里程碑强制)执行。隔离复验记录源码 commit 和 tree、程序集版本与 SHA-256。仅版本号相同无法证明测试加载了同一份程序集。使用临时索引从各自基准应用增量及累计补丁，分别核对结果树。源码包逐文件对照 Git blob，避免工作区换行转换影响核验。

Windows 上 `git archive` 也可能受 `core.autocrlf=true` 影响，导出的文本与 Git blob 字节不同。隔离构建可用 `git -c core.autocrlf=false -c core.eol=lf archive --format=tar -o <输出文件> <提交>`，解包后逐文件核验再构建。直接生成源码包时可用 `git cat-file --batch` 读取原始内容。

修改 CLR 启动或断点绑定后，先直接无参数运行 `DebugTarget.exe` 核对正常输出和退出，再分别经 CLI 与真实 stdio 启动无参数目标。确认实际首次命中 `Work` 并读取当前帧。保留逐轮输出、退出状态、失败和复跑记录。长目标可用于验证持续交互，须与短目标分开统计。

- 全项目强制异步优先。I/O、IPC、进程通信及长请求优先使用原生异步 API，按需要返回 `Task`、`Task<T>` 或其他合适的原生异步形式。取消 `Task<string>` 限制不改变异步原则。不要用 `Task.Run` 包装同步 I/O 来制造异步，也不要在 Dispatcher 上同步等待长操作。
- **跨等待边界保留执行事实**：每个可能跨越队列、CLR 暂停或 UI 线程的操作使用绝对截止时间与取消令牌；排队、执行前和进入应用回调前的可行边界都要复核。已开始执行后的取消或失败只能停止等待并报告 `OutcomeUnknown`；只有确认未开始才可报告 `NotExecuted`、`Expired` 或 `Canceled`。副作用操作的结果未知时先独立核验，不直接重试。后台任务必须被观察或有界收尾；宿主退出时释放会话、缓存与运行时历史，不留下无人持有的 fire-and-forget。
- stdio 的 stdout 只承载 MCP 协议，日志走 stderr；stdio 是唯一 MCP 传输，不新增 HTTP、SSE 或其他传输适配。改启动或日志配置时验证握手无噪声，并运行并发回归。被测试或调试的子进程 stdout/stderr 都须持续排空。相关护栏见 `McpSessionConcurrencyTests`。
- 宿主、`DotNetDebuggerMcp.Client` 与宿主测试项目使用同一稳定版 `ModelContextProtocol`；独立 SDK 合同宿主与 `SdkContractTests` 负责在升级前验证必填/可选、原生类型、可空与显式 null、`structuredContent`/`outputSchema`、`IsError` 及取消传播。产品工具的参数与结果契约按各自语义选择，不要求所有参数带默认值或全部返回字符串。
- 方法优先在约 60 行内保持职责集中。超过 80 行时按职责拆分，天然需要穷举的协议解码及文法分派可保留并说明约束。已有直接 API 调用无需为减少 `switch` 增加 DI 或策略层。
- 修改工具行为时同步真实参数、默认值、必填语义、错误、副作用和关键能力触发条件。用工具目录、握手和实际请求验证可发现性，再同步面向使用者的 README。当前宿主的 SDK 参数绑定和字符串返回是[实现现状](architecture-current.md)，新增或重构以阶段批准的契约为准。跨等待边界保存实际截止、取消和执行阶段，依据目标运行状态表达结果。
- 已有代码继续复用共享文案、缓存键与元数据标识。更新 `CacheSignatures` 时同步核对 `cache_stats` 的工具名映射。现行反编译管道以 `IsErrorResult` 判断文本是否可缓存，改错误文案时须验证错误和取消不入缓存。此约束随 Phase 08 的实际结果契约调整。
- 测试验证业务输入输出、失败口径和状态迁移。新克隆或改动夹具后先运行生成脚本，确认使用本次源码或正式包生成的产物，检查测试日志实际路径。改运行逻辑后完成 Release、相关测试及 Client/CLI 验证。纯文档阶段核对冻结树的作用域、来源与引用。
- 宿主、Core、WPF、Avalonia 按各自 `.csproj` 版本独立发布。只提升有交付内容的包。`vX.Y.Z` 标识递增的发布批次，对应 CHANGELOG 版本段。宿主升版时同步标签和 `.mcp/server.json` 两处版本。仅 Agent 升版时保留宿主版本和清单，批次号仍占用一个标签。推送前须达到[路线图发布门槛](ROADMAP.md#phase-10--最终独立审查)并取得授权。
- 在完整 Git 历史下执行 `pwsh -File tests/release-packages.tests.ps1` 和 `pwsh -File scripts/prepare-release.ps1 -Tag vX.Y.Z -Output <新目录>`，核对 CI 正文提取。脚本以上一可达正式版本标签为基准，拒绝源码漏升版、回退和空批次。宿主包含引擎、会话、反编译器和 Startup Hook。共享构建配置、依赖变动和 API 兼容性仍需人工评估并做隔离安装验证。
- 新包 `repository commit` 必须等于本次提交。复用 Agent 从 NuGet 读取原件，核对仓库、来源提交、项目差异和适配器对 Core 的依赖范围。宿主发布时检查必备条目、Web 残留及三组 DLL 与对应新包或复用原包的 SHA-256。日常源码构建不替代此检查。
- `push/` 只存需上传的包，`assets/` 只存本批次的 Release 附件。上传超时或版本冲突先核对 NuGet 原件，考虑索引延迟。同一提交重跑复用已上传的本批原件，跳过其上传。禁止移动已发布标签。发布后逐包核对来源，比较 Release 与 NuGet 解包条目和程序集字节，排除 NuGet 签名差异。不同机器重建的整包哈希不作线上判据。

```powershell
powershell -ExecutionPolicy Bypass -File tests/Fixtures/generate-testdata.ps1
dotnet build -c Release src/DotNetDebuggerMcp/DotNetDebuggerMcp.csproj
dotnet test --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj
dotnet run -c Release --project src/DotNetDebuggerMcp.Client/DotNetDebuggerMcp.Client.csproj
```

聚焦宿主测试时，在 `dotnet test --project … --` 后使用 `--filter-class`。本仓库 `opencode.json` 的本地 MCP 命令指向 Debug 产物，运行中的服务器可能占用该目录。验证新协议或工具面时可从隔离的 Release 输出启动验证客户端，避免构建覆盖正在使用的可执行文件。

Binding 与运行时对象专项测试前，用 `pwsh -File tests/Fixtures/build-binding-diagnostic-fixtures.ps1 -ArtifactsPath <目录>` 构建，再将 `SHARPSIGHT_BINDING_FIXTURES` 指向该目录。运行时对象夹具启动前校验 `fixture-provenance.json` 的源码指纹及产物哈希。Agent 源码或夹具变更后需重新构建，缺收据的旧目录会被拒绝。

Windows 上长路径开关开启时，`File.Exists` 也可能对无法由 `Process.Start` 启动的 apphost 返回真。实测 264 字符的 WPF 路径返回 Win32 错误 2，扩展路径前缀返回 206，同一文件经短目录联接可启动。先在短路径生成夹具和收据，全程沿用同一绝对路径，记录实际进程映像与哈希。Startup Hook 兼容性用例须与夹具共用同一 `--artifacts-path`，避免另一构建的模块标识干扰兼容性判定。
