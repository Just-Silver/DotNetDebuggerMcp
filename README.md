# DotNet Debugger MCP（DotNetDebuggerMcp）

内置反编译引擎（[ICSharpCode.Decompiler](https://github.com/icsharpcode/ilspy)）与动态调试引擎（ClrDebug/ICorDebug）的 .NET MCP 服务器。在 [opencode](https://opencode.ai) 等 MCP 客户端中直接对 .NET 程序集（dll / exe）做反编译、类型探测、源码写盘与**动态调试**（启动/附加进程、断点、单步、读调用栈与变量、现场改值），以及 **WPF/Avalonia 进程内 UI 调试**（`ui_*` 通过运行时 Agent 读写视觉/逻辑树、属性与绑定、DataContext 与运行时对象、`ICommand`、路由事件；不移动系统光标、不注入系统键鼠）与**原生窗口/元素截图**（`screenshot`）。UI 自动化与截图只走进程内 Agent，不提供外部 UIA 回退、物理输入或桌面/显示器/外部窗口截图。

本页说明现有产品用法。维护者可从[项目文档](docs/README.md)进入开发路线与架构说明。

## 目录

- [环境要求](#环境要求)
- [安装](#安装)
- [接入 opencode](#接入-opencode)
- [核心约定](#核心约定)
- [工具一览](#工具一览)
- [命令行调试](#命令行调试)
- [工具参数](#工具参数)
- [使用示例](#使用示例)
- [第三方组件](#第三方组件)
- [License](#license)

## 环境要求

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Windows（反编译/静态分析跨平台可用；`debug_*` 动态调试与 UI 能力需 Windows）。目标接入方式见下节。远程/服务会话可能读不到目标窗口。

## 安装
### 安装
```bash
dotnet tool install --global DotNetDebuggerMcp --version 2.6.1
```
不加 `--version` 时默认安装 NuGet 上最新已发布版本；指定版本写法为 `--version <版本号>`（如上 `2.6.1`）。

### 升级
```bash
dotnet tool update --global DotNetDebuggerMcp --version 2.6.1
```

### 卸载
```bash
dotnet tool uninstall --global DotNetDebuggerMcp
```

查看版本 / 帮助：`DotNetDebuggerMcp -v` / `DotNetDebuggerMcp -h`

## 运行时 Agent（WPF / Avalonia，UI 与截图的唯一路径）

> 本文描述当前源码中的工具面。已发布旧版的差异见 `CHANGELOG.md`。

**应用已在运行时**，若已通过 NuGet 显式接入或 Startup Hook 自动接入，直接用 `ui_instances` 发现实例，无需重启或再次注入。两种方式共用同一套运行时 Agent 能力。

**启动时自动接入**适合不改源码的应用。用 `ui_launch(commandLine=...)` 正常启动，或用 `debug_launch(commandLine=..., agent=true)` 随 CLR 调试启动。`commandLine` 支持带引号的 apphost 路径和 `dotnet MyApp.dll`，可同时提供参数、`workingDirectory` 和 `environment`。Hook 和 Agent 随宿主安装，无需修改目标项目、安装 NuGet 包或重编译。两个启动工具都不等待 Agent 就绪，CLR 调试仍需由调用方 `debug_continue`。普通的 `debug_launch` 默认不请求 Hook。

目标使用现代 .NET 8 或更高版本；Avalonia 的兼容基线为 11.3.0 或 12.x，同一 Agent 不替换目标框架。禁用 Hook、.NET Framework 4.x、Native AOT 和已运行进程不使用自动接入。没有可确认的启动配置时，不冒险注入；未发现 Agent 不等同于确认未注入。

目标已包含 SharpSight 依赖时，Hook 优先复用可确认兼容的目标程序集，并观察应用已发起的显式初始化，不替它重试。仅引用 Core 时，须与宿主随附 Core 来自同一构建产物才可搭配随附适配器；包版本号相同不等于产物相同。无法证明可安全复用时报告跳过，不替换依赖。已排队或有发现文件不等同于已验证 IPC 握手。

已继承的第三方 `DOTNET_STARTUP_HOOKS` 路径顺序保持不变；通过 `environment` 显式指定它时，将完整的路径列表单独放在一行，避免与其他环境变量混用分号。

**NuGet 显式接入**适合可修改源码、需要自行控制初始化的应用。安装对应框架的包，导入同名命名空间，在启动代码中调用扩展方法后构建并运行应用。沿用应用自身的框架版本。

```bash
dotnet add package SharpSight.Agent.Wpf --version 0.2.0        # WPF
dotnet add package SharpSight.Agent.Avalonia --version 0.2.0   # 目标项目自行保留自己的 Avalonia 版本
```

```csharp
// WPF：App.OnStartup
protected override void OnStartup(StartupEventArgs e)
{
    base.OnStartup(e);
    this.UseSharpSightAgent();
}
```

```csharp
// Avalonia：Program.BuildAvaloniaApp
public static AppBuilder BuildAvaloniaApp()
    => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .UseSharpSightAgent();
```

接入后，`ui_find/ui_action/ui_input/ui_get/ui_wait` 与 `screenshot` 全部走进程内 Agent：
读框架视觉/逻辑树与数据绑定，执行 AutomationPeer、`ICommand` 或路由事件；`ui_input` 通过
`BindingExpression.UpdateSource()` 提交绑定（不依赖失焦）；窗口/元素截图用框架原生离屏渲染
（遮挡、非前台、最小化均可截到真实内容）。`ui_find` 的 `Rect` 为相对目标窗口的设备像素（DIP × 框架 DPI/RenderScaling），与原生截图像素坐标一致。多实例用 `ui_instances` 查看，并以 `instance=<InstanceId|pid>` 精确指定。
已接入应用失败时**不会**回退到外部 UIA、物理输入或桌面截图；未接入 Agent 的进程不支持这些工具。`ui_instances` 只表示发现，不代表连接已验证；启动早期发现文件尚未落盘等「缺少证据」的情形不等同于未注入，可重试或按 `instance` 明确指定。

动作统一返回 `结果: Completed/Dispatched/Rejected/Unsupported/Failed/OutcomeUnknown`；`Dispatched` 表示已派发、业务完成需再用 `ui_get/ui_wait` 验证。请求一旦开始发送，未收到可信最终响应即为 `OutcomeUnknown`（结果可能已生效，先查询实际状态、不要直接重试）；只有服务端确认未执行才返回 `NotExecuted/Expired/Canceled`。`focus`/`windowstate` 及其他可能改变真实前台/键盘焦点的操作默认拒绝（需 `allowForegroundChange=true`）；该授权不隔离业务代码副作用。`screenshot` 原生渲染失败直接返回能力限制，**不**降级桌面截图。

`ui_action` 优先使用 `ui_find` 返回的 `node`。`invoke` 请求控件语义操作，`command` 通过 `CanExecute` 后执行命令，`raise-click` 只派发 Click 路由事件。`ExecuteReturned` 确认命令同步调用已返回。独立虚拟指针、键盘、右键、双击和拖动目前不支持。应用处理器可以产生副作用，请使用 `ui_get` 或 `ui_wait` 核验业务状态。

查点位使用 `ui_hit_test(node=…, x=…, y=…)`：`node` 是 `ui_find` 返回的实例和节点组合引用。点位以节点左上角为原点，默认用局部 DIP；`space=pixels` 对应原生元素 PNG 的局部像素，不是桌面坐标。结果返回当前视觉根和真实命中，可能命中同一根中遮盖锚点的控件；不移动指针、不派发输入，也不复用其他实例的同号节点。

调试绑定时，将 `ui_find` 返回的完整 `node` 和精确的 `property` 交给 `ui_binding_inspect`。结果包含有效值、框架原生的属性来源、绑定信息和验证错误。WPF 能报告简单绑定当前解析的源对象与成员。Avalonia 报告表达式公开描述、DataContext 与控件验证状态，框架未公开的实际源、Path 或模式显示 `Unknown`。可显式提供 `dataContextPath` 读取当前 DataContext 的候选成员，例如 `Users[0].Name`。这会执行应用的公共 getter 或索引器，结果作为独立证据展示。

使用同一个节点引用调用 `ui_layout` 查看当前布局，调用 `ui_property_source` 查看属性优先级和可安全读取的值。`ui_appearance` 读取样式、当前模板和已生成节点或主题状态。`ui_resource_declarations` 按精确字符串 Key 列出资源声明和字典作用域。样式、模板和资源结果提供 `scan.isComplete` 与 `scan.gaps`，说明空结果的实际覆盖范围。 [UI 深度诊断](docs/runtime-ui-diagnostics.md)

`ui_binding_update` 接受明确的 `direction=source|target`。`Dispatched` 表示框架更新调用已返回，可通过实际源值、目标值和验证状态判断业务结果。`ui_property_watch` 在有界时间内观察指定属性，可从另一次请求驱动变化。结果包含初值、末值、变化次数和时间戳，缺少修改者证据时显示 `Unknown`。`PendingDispatcher` 表示采集已经结束，退订仍待 UI 线程处理。待确认的退订继续占用同一 Dispatcher 的观察名额。

`ui_binding_errors` 用 `action=start` 启用持续采集，默认查询当前实例保留的历史，`action=stop` 停止采集并保留记录。可按节点、目标类型、属性与时间筛选，同一实例继续用结果里的下一游标查询。WPF 使用应用现有绑定 trace，并采集绑定声明启用的验证事件。Avalonia 启用时需避免应用同时替换日志 sink。历史错误发生后的绑定状态可用 `ui_binding_inspect` 查证。 [采集覆盖与生命周期](docs/runtime-binding-diagnostics.md)

`ui_datacontext` 按 `node` 读取控件与父级 DataContext 证据并返回对象引用。`ui_object_inspect` 按节点或引用检查声明元数据。`ui_object_read` 用引用显式读取成员，或提供 `offset` 直接分页读取根集合。`ui_object_watch` 观察 DataContext、CLR 属性或集合通知。引用只归属产出它的实例。`ui_command_inspect` 默认检查命令槽，`canExecute=true` 才调用 `CanExecute`，`prepareExecution=true` 可准备一次性票据（约 1 分钟有效，每实例 64 张，同一张只消费一次）。WPF 仅传 `name` 仍只发现。按 `name` 主动查询、准备或消费重核时可能读取自定义命令 Getter，Getter 和 `CanExecute` 都可能产生业务副作用。节点命令主动检查和执行要求控件及适用的路由目标仍在有效 UI 根，`ui_action command` 在 `CanExecute` 前后也进行校验。路由目标不可证时返回 `TargetUnsupported`。`ui_command_execute` 消费票据时须指定同一个实例。`TicketUnavailable` 只确认本次没有调用 `Execute`，此前请求的结果仍须独立核验，新票据没有业务幂等性。行动日志省略票据、原始对象选择器和读数。`ExecuteReturned` 仅确认 `Execute` 返回，业务结果可用 `ui_get`、`ui_wait` 或对象读取核验。`OutcomeUnknown` 时先独立核验业务状态，禁止自动重新签发票据再执行。详见[运行时对象诊断](docs/runtime-object-diagnostics.md)。

已知边界：`windowstate=normal` 在 Avalonia 可能激活窗口；`HwndHost/NativeControlHost` 等原生子表面
可能截为空白；目标被 CLR 调试器暂停时 Agent 不响应，UI 工具会直接返回「请先 debug_continue」。

## 接入 opencode

### opencode v2

`opencode.json`（或 `opencode.jsonc`）中注册本地 MCP，服务器名称放在 `mcp.servers` 下：

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "servers": {
      "DotNetDebugger": {
        "type": "local",
        "command": ["DotNetDebuggerMcp"]
      }
    }
  }
}
```

### opencode v1

v1 中服务器名称直接放在 `mcp` 下（v2 仍兼容此写法）：

```json
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "DotNetDebugger": {
      "type": "local",
      "command": ["DotNetDebuggerMcp"]
    }
  }
}
```

重启 opencode 后工具以 `dotnetdebugger_*` 前缀暴露（v2 中工具名为 `<服务器名>_<工具名>`）。`assembly` / `outputDir` 的相对路径以 opencode 会话的工作目录解析。

## 核心约定

- **连接**。MCP 通过 stdio 提供全部工具。OpenCode 默认可通过 Code Mode 搜索和调用工具。UI 和截图的实际可用性由目标框架、Agent 接入状态和具体操作授权决定。
- **调试数据**。调试工具返回应用的可观察原值（不做通用自动脱敏），可能包含敏感信息；AI 客户端可能将结果发送给远程模型。
- **静态分析输出**：`程序集 / 目标 / 总行数 / 当前输出 / 剩余` + `---` 分隔线，命中缓存时追加 `缓存: 命中`。
- **行号与分页**：结果按 `行号<TAB>内容` 输出，默认返回前约 8 KB，可用 `lines="start-end"`（如 `200-400`）按行号分页，单次最多约 32 KB。
- **静态分析缓存**：反编译和元数据查询按 `程序集 + 参数` 共享缓存（64 MB LRU，固定 30 分钟滑动过期 + 5 分钟定时清理，程序集更新自动失效），超时/失败不入缓存。
- **类型名格式**：与 `dotnetdebugger_list_types` 输出一致（`命名空间.类型`，嵌套用 `+`，泛型带 arity 如 ``GenericBox`1``），行首类别前缀（如 `class Foo.Bar`）可直接复用。
- **Token 闭环**：`dotnetdebugger_signature` 每行行尾附成员 token（`0x06…`），`#MEMBER` 分隔行含 `token`，均可直接用于 `dotnetdebugger_decompile_member` / `dotnetdebugger_decompile_il` / `dotnetdebugger_call_edges` / `dotnetdebugger_call_sequence` / `dotnetdebugger_field_access` 精确定位。

## 工具一览

### 反编译

| 工具 | 用途 |
| ---- | ---- |
| `dotnetdebugger_decompile` | 按类型反编译源码到 stdout（类型级，含全部成员） |
| `dotnetdebugger_decompile_member` | 按成员名子串或 token 反编译一个或多个成员，多匹配合并输出、超 20 个仅列签名 |
| `dotnetdebugger_decompile_il` | 按方法 token（`0x06…`）反汇编方法体为 IL 文本——async 状态机等编译器生成类型反编译为 C# 失败/难读时的 IL 兜底 |
| `dotnetdebugger_decompile_to_dir` | 反编译写入目录（全量或 `typeName` 逗号分隔批量，单文件输出） |
| `dotnetdebugger_call_sequence` | 从起始方法出发的正向调用序列 + 被调用内部成员反编译 |

### 结构探测（纯元数据，秒回）

| 工具 | 用途 |
| ---- | ---- |
| `dotnetdebugger_list_types` | 列出实体类型（c/i/s/d/e 可组合），支持名称/命名空间子串过滤；默认过滤编译器生成类型 |
| `dotnetdebugger_signature` | 类型成员签名 API 地图（字段/方法/属性/事件），行尾附 token（`0x06` 方法/`0x04` 字段等） |
| `dotnetdebugger_hierarchy` | 基类链（上溯 `System.Object`）/ 接口 / 程序集内继承实现者；`includeIndirect=true` 一次返回全部间接后代 |
| `dotnetdebugger_dependencies` | 成员签名引用的内部类型及反向引用；`includeExternal=true` 追加 `全名 [程序集名]` 外部类型 |
| `dotnetdebugger_call_edges` | 方法体调用关系清单（双向，扫描 `call`/`callvirt`/`newobj` 等）；`token` 模式反向定位调用点，`includeExternal` 同上 |
| `dotnetdebugger_interface_usage` | 接口组合视图：实现者 + 调用点（`类型::成员 → 接口成员`）+ 签名引用；`includeIndirect` 含子接口/实现者子类 |
| `dotnetdebugger_generic_instantiations` | 泛型实例化的两段使用点：签名中 / 方法体调用中；`typeName` 可带或不带 `` `1`` arity |
| `dotnetdebugger_search_literals` | 按字符串字面量子串反查成员（忽略大小写），输出 `类型::成员 字符串值 token`。默认跳过编译器生成类型；找 async 方法/lambda 里的字面量（位于生成的状态机/闭包类型内）需 `includeCompilerGenerated=true` |
| `dotnetdebugger_field_access` | 追踪字段的读/写/取地址三段来源（空段输出 `（无）`） |
| `dotnetdebugger_assembly_info` | 程序集概览：名称版本、目标框架、引用清单、类型计数、入口点 |

### 辅助

| 工具 | 用途 |
| ---- | ---- |
| `dotnetdebugger_cache_stats` | 共享缓存状态：占用/上限、条目数、命中率与逐条明细 |

### 动态调试（需可启动/附加的 .NET 进程）

| 工具 | 用途 |
| ---- | ---- |
| `dotnetdebugger_debug_processes` | 列出本机可附加的 .NET 进程（pid/进程名/CLR 版本，dbgshim 权威探测——只列实际探测到 CLR 的进程，无 CLR 进程不误列；调试器自身已排除；`contains` 进程名子串过滤；进程名排序，当前会话目标行标注「← 当前会话」，超 100 条截断提示用 contains）——选 pid 后 `debug_attach`。存在当前会话目标时，其 .NET 子孙进程行尾标注父链（「← 会话目标(X) 的子进程/第N代孙进程（父 Y）」）并附切换引导 |
| `dotnetdebugger_debug_launch` / `dotnetdebugger_debug_attach` | 启动或附加 .NET 进程。可解析托管入口时，launch 自动运行到 Main 首指令前停住。此时启动钩子可能已执行。入口停顿失败会报错，无法解析入口时停在启动期。attach 停在附加时的执行点。`debug_launch` 支持 `workingDirectory`（默认目标 exe 所在目录）与 `environment`（KEY=VALUE 多行或分号分隔）。返回与 `debug_wait` 均含目标 pid，launch 另返回实际工作目录。 |
| `dotnetdebugger_debug_breakpoint` | 断点管理（`action=set`(默认)/`list`/`remove`/`clear`），四种定位：模块+方法 token+IL offset（未加载模块登记待绑定）、`typeName`+`memberName`、`typeName`+`line`、`sourcePath`+`line`（PDB 源码行）；可选 `hitCount` 与 `mode`（stop/trace）、`condition`；`remove` 用 `id`（取 `list` 输出的 `id=N`） |
| `dotnetdebugger_debug_continue` / `dotnetdebugger_debug_step` / `dotnetdebugger_debug_wait` | 继续执行 / 单步（`kind=into/over/out`，进程需停在断点）/ 查看或等待停点（`waitSeconds=0`(默认)立即返回会话状态，>0 等待命中，直接返回停点现场） |
| `dotnetdebugger_debug_run_to` | 运行到目标位置后停下（对标 VS 运行到光标处 / Run to Cursor）：在目标处设一次性临时断点并继续运行，命中即停、**临时断点自动移除**。目标定位同 `debug_breakpoint` 的 `typeName`+`line`（decompile 输出行号）或 `typeName`+`memberName`（方法名子串，命中唯一方法）。超时 / 命中其它断点 / 进程退出均返回对应提示且临时断点一并自动清理。单步后立即调用亦可靠（自动跳过 continue 前旧快照与残留单步停点）。边界：只对「目标会被进程自然执行到」有效——停住不自己走的路径请改用普通断点 + `debug_continue` |
| `dotnetdebugger_debug_timeline` | 查看当前会话的日志+事件+agent 动作统一时间线（按时间对齐复盘：先 A 日志→命中 B 断点→agent 改值→再 C 异常）。三源：目标进程输出（`log`，仅 launch 会话有）、调试事件（`bp`/`step`/`exc`/`skip`/`obs`/`trc`/`state`/`engine`）、agent 动作（`act`）。`obs` 是显式启用的非暂停 CLR 异常阶段观察。`lines` 取最近 N 条（默认 100），`contains` 子串过滤（忽略大小写），`kind` 按源筛选；头部报告保留数量、事件历史淘汰数与显示行数、时间范围 |
| `dotnetdebugger_debug_output` | 查看被调试进程的控制台输出（stdout/stderr，旧→新；仅 launch 会话捕获，运行中可随时拉取） |
| `dotnetdebugger_debug_frame` / `dotnetdebugger_debug_threads` | 一次读停点现场（调用栈 + 当前帧变量，`names` 按名白名单）/ 列托管线程 |
| `dotnetdebugger_debug_modules` | 列出当前调试会话已加载的模块（短名 + 磁盘路径）——确认目标程序集是否已加载，行/成员/源码行断点定位排障 |
| `dotnetdebugger_debug_evaluate` | 求值表达式读当前值（纯读、无副作用，进程停时）：成员访问 `a.b.c`、数组/字符串**任意下标** `a[i]`（引擎按路径直读，不受变量树一级 32 子项截断限制）、一元 `!`、单次比较（`== != < <= > >=`）、字面量 int/string/true/false/null。属性不可直接读——按 `X→_x→_X→<X>k__BackingField` 字段约定降级，未命中报错附可用字段清单；未知根名报错附可用变量清单；异常停点伪根 `$exception` 可直接求值（如 `$exception._message`、`$exception.InnerException`）。不支持算术/方法调用/赋值/链式比较/括号 |
| `dotnetdebugger_debug_object` | **对象结构受控递归下钻（D1）**：把已定位的对象/数组按 `depth` 层展开 children（默认 2，上限 6），每层字段/元素上限 `limit`（默认 32，范围 1-128），同路径环输出 `<cyclic>` 占位不再下钻——探索「对象里有什么」逐级展开，不盲猜路径。`path` 同 `debug_evaluate`（根=栈顶帧局部/参数名 + 字段/下标，支持 `$exception` 伪根如 `$exception.InnerException`）；标量/字符串/null 终值返回中文「不是对象/数组」提示。**与 `debug_evaluate` 分工：它取标量值，本工具看结构** |
| `dotnetdebugger_debug_set` | **停点现场改写（W1）**：把局部变量/参数/对象字段/数组元素改成给定值，返回「原值 → 新值」回显（防误判改写是否触及原因）。`path` 同 `debug_evaluate`（根=局部/参数名 + 字段/下标）；`value` 支持 `null`（引用置空）/ `true`/`false` / 数字（**无符号 `0x` 十六进制**，或**带符号十进制**整数/小数/科学计数，可带 `m/f/d` 后缀；小数/后缀按目标类型转换——浮点目标接受，整型拒小数/后缀，**decimal 目标 v1 不支持**（如 `order.Total`，中文降级提示）；**枚举仅底层 GenericValue 形态可写整数值，enum 对象字段 v1 降级**（如 `h.Kind`，中文降级提示））/ 同帧另一条对象路径（引用重定向如 `cfg.Backup`）。不支持改 readonly/const/静态字段、构造新对象、字符串内容（双引号/单引号文本不在文法内，char 用整数码点写）。**风险：写目标进程内存可能使其崩溃——只改确认的变量；目标引用当前为 null 时的重定向不做类型校验（无 deref 对象可比），需自行保证同型；改完 `debug_continue` 观察行为** |
| `dotnetdebugger_debug_exceptions` | 异常控制与观察（`action=set`/`clear` 设置 first-chance 停点过滤；`observe`/`unobserve` 显式开关不暂停的有界阶段观察；`status` 分开报告当前配置与事件历史）。观察到 500 条自动停止；历史有淘汰时会提示不完整 |
| `dotnetdebugger_debug_session` | 会话收尾（`action` 必填）：`disconnect`=断开调试、目标继续运行 / `terminate`=强制结束目标 / `reset`=强制释放会话但不杀目标（disconnect 失败或状态不一致时收口） |

> 全部工具内置引擎，无需额外安装。除写盘外均支持 `lines` 分页；反编译类额外支持 `timeoutSeconds`（默认 30s）。
用 `debug_launch` 或 `debug_attach` 建立调试会话，再用 `debug_breakpoint` 设置断点。位置可以来自元数据 token、类型与成员名、反编译行号或 PDB 源文件行号。`debug_continue` 恢复执行，`debug_wait` 等待停点或读取当前状态，`debug_frame` 读取栈和变量。用 `debug_evaluate` 读取标量、`debug_object` 展开对象或数组、`debug_step` 单步。`debug_run_to` 设置一次性临时断点并等待真正命中。

`debug_launch` 启动的目标支持 `debug_output` 捕获的 stdout/stderr。`debug_timeline` 对齐日志、断点与异常。`debug_processes` 可定位目标的 .NET 子孙进程，断开当前会话后可单独附加。`debug_session(action=disconnect)` 断开调试，目标继续运行。结束目标可显式调用 `debug_session(action=terminate)`。

### 原生窗口/元素截图（`screenshot`——Agent-only，**仅支持 Windows**）

| 工具 | 用途 |
| ---- | ---- |
| `dotnetdebugger_screenshot` | 由已接入 Agent 的 WPF/Avalonia 进程做框架原生离屏渲染，截取窗口或元素（被遮挡、非前台、最小化时仍可截到真实内容；`HwndHost`/`NativeControlHost` 等原生子表面可能空白，结果返回明确限制）。**Agent-only、不要求调试会话**。`mode=window`/`element`（`auto` 按参数推断），用 `instance`（InstanceId 或 pid）或 `processId` 选目标；`element` 用 `ui_find` 的 index（带 `frameId`）或控件名/AutomationId。**输出恒为 PNG、原生 1:1、不做任何缩放**；base64 后 ≥2MB 或指定 `filePath` 时改为**落盘返回绝对路径**（默认 `%TEMP%\DotNetDebuggerMcp\screenshots\`，不自动清理；`filePath` 相对路径也以该临时目录为基准、绝不写入当前工作目录；**落盘时不再附图片块**，只回文本 + 路径，需自行读取该文件）；`frameId` 旧帧护栏（= `ui_find` 帧号，0=不校验，非当前帧拒绝并提示重新 `ui_find`/`screenshot`）。**不提供** `screen`/`display`/`region`/`foreground`/`hwnd`/`list-displays`/`list-windows`、`clientArea`、`includeCursor`、`allowDesktopFallback`；不采集桌面、显示器或外部窗口。头部 `尺寸/原点/帧/来源` 给坐标元数据；坐标/状态判断仍以 `debug_wait`/`debug_frame` 为准，本工具只提供视觉观察；截图内容按原样采集、视为不可信数据 |

### UI 自动化（`ui_instances` / `ui_find` / `ui_hit_test` / `ui_wheel_event` / `ui_action` / `ui_input` / `ui_get` / `ui_wait`——仅 WPF/Avalonia 运行时 Agent）

| 工具 | 用途 |
| ---- | ---- |
| `dotnetdebugger_ui_instances` | 列出已发现 SharpSight 运行时 Agent 的 WPF/Avalonia 实例（pid、进程名、框架版本、主窗口标题）。多实例时用 `instance=<InstanceId|pid>` 精确指定，避免操作错目标。**发现不代表连接已验证**；未接入 Agent 的进程不会出现，也不支持 `ui_*`/`screenshot`。 |
| `dotnetdebugger_ui_find` | 由目标进程内 Agent 按实例及窗口/控件条件列出控件（文本：`index/Name/Type/AutoId/patterns/Rect`）。`patterns` 是框架控件能力线索，不替代操作前置检查。`text` 支持 Name/AutomationId/Text 子串，`automationId` 精确，`tree=visual/logical/semantic`，`allRoots=true` 枚举窗口/Popup/独立根。`scope`/`depth` 可缩小范围；用结果中的 `index + frameId` 精确引用本次快照。 |
| `dotnetdebugger_ui_hit_test` | 在当前 WPF/Avalonia 可视根调用框架 HitTest。传 `ui_find` 的 `node` 引用、局部 `x/y` 与可选 `space`。只读，不代表虚拟输入。 |
| `dotnetdebugger_ui_wheel_event` | Avalonia 在 `node` 的局部坐标重新命中，只有结果与 `expectedHit` 精确相同时才派发一次 `PointerWheelChanged`。返回实际命中和根节点。先用 `ui_hit_test` 取得 `expectedHit`。`Dispatched` 表示已派发，业务结果需另行核验。WPF 返回 `Unsupported`。 |
| `dotnetdebugger_ui_action` | 执行 `invoke`、`toggle`、`select`、`expand`、`collapse`、`scroll`、`scrollintoview`、`command`、`raise-click`、`focus` 或 `windowstate`。`node` 精确指定实例和节点。也可用 `index+frameId` 或 `name/type` 即时唯一定位。`focus`、`windowstate` 等可能改变真实前台或键盘焦点的操作需 `allowForegroundChange=true`。操作写入 AgentActionLog。 |
| `dotnetdebugger_ui_input` | 写控件框架属性，默认 `commit=true` 调用 `BindingExpression.UpdateSource()`（WPF）或 `BindingExpressionBase.UpdateSource()`（Avalonia）提交。`commit=false` 只写属性。使用 `name/type` 或 `index+frameId` 定位。操作写入 AgentActionLog。 |
| `dotnetdebugger_ui_get` | 读取控件 `value`、`name`、`toggle`、`selected`、`expandstate`、`rangevalue`、`enabled`、`offscreen`、`rect`、`helptext` 或 `binding`。使用 `name/type` 或快照 `index` 定位，`frameId` 可防止读取过期帧。 |
| `dotnetdebugger_ui_binding_inspect` | 按完整节点引用和属性检查绑定、有效值来源和验证错误。检查默认仅读框架已公开的状态。显式请求可另读应用 CLR 成员。 |
| `ui_layout` | 读取布局有效性、测量和安排结果、约束及视觉父级信息。 |
| `ui_property_source` | 按属性名读取当前框架来源证据与可安全取得的有效值。 |
| `ui_appearance` | 按 `kind` 读取 `style`、`template` 或 `theme` 证据。 |
| `ui_resource_declarations` | 按精确字符串 `key` 读取资源声明的位置与字典关系。 |
| `dotnetdebugger_ui_binding_errors` | 显式启停绑定错误采集，读取有界历史和通道状态，支持筛选及增量查询。 |
| `dotnetdebugger_ui_runtime_logs` | 显式启停进程内框架日志观察并读取有界历史；WPF 被动观察公开 PresentationTraceSources，Avalonia 只观察实际送达应用 Logger.Sink 的记录。不是目标应用全部日志；不改变应用日志开关或 sink 所有权。支持级别、类别、来源、文本、时间及增量游标筛选。 |
| `dotnetdebugger_ui_binding_update` | 对指定属性的绑定显式请求源或目标更新，并返回前后观察。`Dispatched` 表示更新调用已发出。 |
| `dotnetdebugger_ui_property_watch` | 有界观察指定属性的有效值变化。一个调用返回初值、末值、总次数和变化样本。 |
| `dotnetdebugger_ui_datacontext` | 按 `node` 读取控件与父级 DataContext 证据（只读框架快照，不调用业务 getter）：控件/上下文对象及其可下钻引用、来源、值证据与父级对比（`SameReference/Different/BothNull/Unknown`）。对象引用只归属产出它的实例。 |
| `dotnetdebugger_ui_object_inspect` | 检查运行时对象的成员结构：`node`（控件对象）与 `reference`（先前返回的对象引用）二选一，`kind` 默认 `all`，`offset`/`limit` 分页。默认非求值，不调用业务 getter。 |
| `dotnetdebugger_ui_object_read` | 按对象引用读取路径或字段。仅提供 `reference` 和显式 `offset` 时分页读取根集合；getter、索引器或枚举器可能执行应用代码。`offset` 默认 -1。 |
| `dotnetdebugger_ui_object_watch` | 有界观察对象变化，`node` 与 `reference` 二选一，`kind` 默认 `property`，可按 CLR 属性名过滤。时长默认 2000 毫秒，范围 100–15000。结果单列退订状态。 |
| `dotnetdebugger_ui_command_inspect` | 检查命令槽/命令对象（`node` 与 `reference` 二选一，多槽用 `name` 选定）。默认只发现：`canExecute=false` 不调用 `CanExecute`、`prepareExecution=false` 不准备票据；`parameterMode` 默认 `auto`（`control/null/none/reference/string` 成对携带参数值）。`prepareExecution=true` 返回一次性票据（约 1 分钟、每实例 64 张，同一张只消费一次）。显式查询/准备与 WPF 按 `name` 主动查询都会执行应用代码（可能有业务副作用），WPF 执行前的关联重核会重复读取命令属性 getter；路由目标不可证返回 `TargetUnsupported`，不给绕过方式。 |
| `dotnetdebugger_ui_command_execute` | 消费 `ui_command_inspect` 的一次性票据执行命令（请求只含票据）。`instance` 必填且须与票据前缀一致；重复使用返回 `NotExecuted/TicketUnavailable`，只确认本次没有调用 `Execute`、不判断此前请求结果，重新准备票据是新的业务执行、不幂等。`ExecuteReturned` 仅表示 `Execute` 返回、不代表业务完成；`Dispatched` 后用 `ui_get/ui_wait` 核验业务完成，`OutcomeUnknown` 先独立核验业务状态、不要自动重签再执行。 |
| `dotnetdebugger_ui_wait` | 宿主受控短采样等待 UI 条件：`condition=present/absent/equals/changed`。`present` 等控件出现；`absent` 只有全根完整扫描的零匹配才成立；`equals` 按属性白名单及 JSON 标量类型精确比较；`changed` 固定首次唯一匹配的节点 ID 和真实基线。定位字段精确匹配并按「与」组合。超时保留最后三值判定，区分已知未满足与 Unknown；进程暂停、截断或不完整扫描不判消失。采样不在 Agent 内长时间等待。 |

> 上述工具需要待调试进程中的 `SharpSight.Agent.Wpf` 或 `SharpSight.Agent.Avalonia`。动作走进程内公开框架能力，写值可提交绑定，截图使用框架原生离屏渲染。`raise-click` 和 `ui_wheel_event` 提供单次路由事件派发。
>
> 宿主和 Agent 的 IPC 版本须一致（当前 v7）。用 `ui_instances` 发现目标，`ui_find` 读取控件及能力，按 `node` 或 `index+frameId` 调用 `ui_action`，再用 `ui_get` 或 `ui_wait` 核验状态。应用处理器可以自行激活窗口、打开对话框或触发其他业务副作用。需要查业务代码时可另设 CLR 断点。`ui_runtime_logs` 覆盖框架实际送达的公开日志通道。

### 运行时证据历史

`runtime_history` 查询当前宿主曾采集的 CLR 和 Agent 证据。可按 `instance`、`application`、`pid`、`kind`、`subject` 和时间筛选。默认查索引。需要直接查看某个实例的控件查找结果时，传 `{"instance":"实际实例标识","kind":"find","includeEvidence":true,"limit":3}`，从 `entries[].evidence` 读取原件。也可用 `id` 精确读取一条。

翻页时保留筛选条件和第一页的 `throughId`，把 `nextAfterId` 作为下一页的 `afterId`。`budgetLimited` 表示输出受限。遇到 `fragment`，保留首段 `json`，用同条 `id` 和 `offset=fragment.nextOffset` 读取 `entry.fragment`，直到 `nextOffset` 为空。按顺序拼接各段 `json` 后再解析。[历史容量和输出预算](docs/architecture-current.md#运行时证据历史runtimehistory) 分开计算。

历史以运行实例为键并保存在宿主内存，宿主退出即清空、不持久化。`evictedThroughId` 表示淘汰边界，`evidenceRetained` 表示原件能否取回。应用退出后仍可查询该宿主内的旧实例，操作前须重新取得当前实例及目标。历史只保存运行时证据，排除截图、静态分析、传输凭证和执行票据。

核对 CLR 现场时，请使用 `debug_launch`、`debug_attach` 或 `debug_wait` 返回的会话 id。`debug_set` 的 `value` 使用字符串文法，例如 `"99"` 或 `"null"`。若写后回读失败，`OutcomeUnknown` 表示实际值待确认。先核对原会话、停点和 `debug_evaluate` 的读数，避免重复写入。

`ui_wait` 的 `equals` 使用 JSON 标量。`IsChecked` 传 `true`、`false` 或 `null`，`Text` 传字符串。省略 `value` 会报缺项。空字符串及首尾空白参与属性值的精确比较。定位参数 `text` 保留首尾空白，拒绝空字符串。临时连接失败不能证明控件消失。

## 命令行调试

MCP 模式外，`DotNetDebuggerMcp` 可直接以命令行执行同等功能，便于本地调试。参数与 MCP 工具一一对应。

### 反编译

```bash
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.Program                          # dotnetdebugger_decompile
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.Program -mn Main                  # dotnetdebugger_decompile_member 按名
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -mn Main                                   # 跨程序集按名（省略 -t）
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -tt 0x02000004 -mn Main                    # 按类型 token 消歧后搜成员
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -o src                                     # dotnetdebugger_decompile_to_dir 全量
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -o src -t "MyApp.IWorker,MyApp.Worker"     # 批量写盘多类型
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -o src -p --nested-directories             # dotnetdebugger_decompile_to_dir --project
```

> `dotnetdebugger_decompile_il`（方法体 IL 反汇编）当前仅 MCP 工具可用、无命令行开关——需在 MCP 客户端内按方法 token 调用（agent 场景）。

### 结构探测

```bash
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -ai                                        # dotnetdebugger_assembly_info
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -l csi                                     # dotnetdebugger_list_types
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -l c -nc Box -ns MyApp.Core                 # 名称/命名空间过滤
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.Program -s                        # dotnetdebugger_signature
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.Program -hc [-i]                  # dotnetdebugger_hierarchy (-i 含间接后代)
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.Program -d [-x]                   # dotnetdebugger_dependencies (-x 含外部)
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.Program -cg [-x]                  # dotnetdebugger_call_edges
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -cg -tk 0x06000005                         # 按方法 token 反向定位调用者
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.IWorker -iu [-i]                  # dotnetdebugger_interface_usage
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.GenericBox -gi                    # dotnetdebugger_generic_instantiations
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -ss "配置Key" [-t MyApp.Program]           # dotnetdebugger_search_literals
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -fa -t MyApp.Program -fn _count            # dotnetdebugger_field_access 按名
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -fa -tk 0x04000005                         # 按字段 token
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -t MyApp.Program -mn Parse -cc [-x]        # dotnetdebugger_call_sequence
DotNetDebuggerMcp -a bin/Debug/MyApp.dll -cc -tk 0x06000010                         # 按方法 token 定位起始方法
```

### 通用参数

| 短参 | 长参 | 说明 |
| ---- | ---- | ---- |
| `-a` | `--assembly` | 程序集路径（.dll/.exe），相对 CWD 解析 |
| `-t` | `--type` | 类型全名 |
| `-mn` | `--membername` | 成员名子串（忽略大小写） |
| `-tt` | `--typetoken` | 类型 token（`0x02` 开头），用于 `typeName` 歧义消歧 |
| `-tk` | `--token` | 方法/字段 token（方法 `0x06` / 字段 `0x04`），精确定位 |
| `-s` | `--signatures` | 成员签名（需 `-t`） |
| `-hc` | `--hierarchy` | 继承/接口关系（需 `-t`） |
| `-d` | `--dependencies` | 内部引用（需 `-t`） |
| `-cg` | `--callgraph` | 方法体调用关系 |
| `-iu` | `--interfaceusage` | 接口使用情况（需 `-t` 为接口） |
| `-gi` | `--genericinstantiations` | 泛型实例化使用点（需 `-t`） |
| `-cc` | `--callchain` | 调用序列 + 被调成员反编译 |
| `-ai` | `--assembly-info` | 程序集概览 |
| `-l` | `--list` | 类型类别（c/i/s/d/e 可组合） |
| `-nc` | `--namecontains` | 类型名子串过滤（配合 `-l`） |
| `-ns` | `--namespacecontains` | 命名空间子串过滤（配合 `-l`） |
| `-ss` | `--searchstring` | 字符串字面量子串反查 |
| `-fa` | `--fieldaccess` | 字段读写点追踪 |
| `-fn` | *(field name)* | 字段名（配合 `-fa`） |
| `-o` | `--outputdir` | 输出目录 |
| `-p` | `--project` | 项目形式（配合 `-o`） |
| | `--nested-directories` | 按命名空间嵌套目录（仅 `-p`） |
| `-i` | `--indirect` | 含全部间接后代/实现者（配合 `-hc`/`-iu`） |
| `-x` | `--external` | 同时输出/展开跨程序集外部类型（配合 `-d`/`-cg`/`-cc`） |
| `-ln` | `--lines` | 行号分页 `start-end` |
| | `--timeout` | 超时秒数（默认 30） |
| `-c` | `--check` | 检查 DotNetDebuggerMcp 新版本（无需 `-a`） |
| `-v` | `--version` | 版本号 |
| `-h` | `--help` | 帮助 |

## 工具参数

### `dotnetdebugger_decompile`

| 参数 | 说明 | 必填 | 默认 |
| ---- | ---- | ---- | ---- |
| `assembly` | 目标程序集路径 | 是 | — |
| `typeName` | 类型全名 | 是 | — |
| `lines` | 行号范围 `start-end`，缺省前约 8 KB | 否 | — |
| `timeoutSeconds` | 超时秒数 | 否 | 30 |

### `dotnetdebugger_decompile_member`

| 参数 | 说明 | 必填 | 默认 |
| ---- | ---- | ---- | ---- |
| `assembly` | 目标程序集路径 | 是 | — |
| `typeName` | 限定类型内搜索；省略则跨程序集（提供 `token` 时可不填） | 否 | — |
| `memberName` | 成员名子串，忽略大小写（提供 `token` 时可不填） | 否 | — |
| `token` | 成员 token（如 `0x06000005`），提供时忽略 `memberName` | 否 | — |
| `typeToken` | 类型 token（`0x02` 开头），用于歧义消歧 | 否 | — |
| `lines` | 行号范围 | 否 | — |
| `timeoutSeconds` | 超时秒数 | 否 | 30 |

多匹配合并输出、各成员前 `#MEMBER {"name","token","type"}` 分隔行；超过 20 个仅返回签名清单；无匹配时附相近成员名。

### `dotnetdebugger_decompile_il`

| 参数 | 说明 | 必填 | 默认 |
| ---- | ---- | ---- | ---- |
| `assembly` | 目标程序集路径 | 是 | — |
| `token` | 方法定义 token（`0x06` 开头，如 `0x06000005`） | 是 | — |
| `lines` | 行号范围 | 否 | — |
| `timeoutSeconds` | 超时秒数 | 否 | 30 |

按方法 token 反汇编方法体为 IL 文本（ILSpy 风格：头部注释 RVA/Header size/Code size、`.maxstack`/`.locals`、结构化 `.try`/`catch`/`finally`/循环块、每条指令行首 `IL_xxxx` 偏移标签）。行号体系独立于 C# 反编译视图（不与 `decompile`/`decompile_member` 行号对齐）。字段/属性/事件 token（非 `0x06`）返回「不是方法定义」提示。

### `dotnetdebugger_decompile_to_dir`（`project=true` 输出可编译项目）

| 参数 | 说明 | 必填 | 默认 |
| ---- | ---- | ---- | ---- |
| `assembly` | 目标程序集路径 | 是 | — |
| `outputDir` | 输出目录 | 是 | — |
| `typeName` | （仅 to_dir）限定类型，逗号分隔批量写盘；省略=全量 | 否 | 空=全量 |
| `nestedDirectories` | （仅 to_project）按命名空间嵌套目录 | 否 | true |
| `timeoutSeconds` | 超时秒数 | 否 | 30 |

### `dotnetdebugger_list_types`

| 参数 | 说明 | 必填 | 默认 |
| ---- | ---- | ---- | ---- |
| `assembly` | 目标程序集路径 | 是 | — |
| `categories` | 类别：c=class, i=interface, s=struct, d=delegate, e=enum，可组合如 `csi` | 是 | — |
| `nameContains` | 类型名子串过滤，忽略大小写 | 否 | 空=不过滤 |
| `namespaceContains` | 命名空间子串过滤，忽略大小写 | 否 | 空=不过滤 |
| `lines` | 行号范围 | 否 | — |

### `dotnetdebugger_signature`

| 参数 | 说明 | 必填 | 默认 |
| ---- | ---- | ---- | ---- |
| `assembly` | 目标程序集路径 | 是 | — |
| `typeName` | 类型全名 | 是 | — |
| `lines` | 行号范围 | 否 | — |

每行一成员签名，行尾附 token（`0x06`/`0x04`/`0x17`/`0x14`），可直接用于 `decompile_member`（`0x06` 方法 token 亦可用于 `decompile_il`）；未找到时附相近类型名。

### `dotnetdebugger_hierarchy` / `dotnetdebugger_interface_usage` / `dotnetdebugger_generic_instantiations`

| 工具 | 参数 | 说明 |
| ---- | ---- | ---- |
| `dotnetdebugger_hierarchy` | `assembly` + `typeName` 必填，`includeIndirect` 默认 false，`lines` | 基类链/接口/继承实现者；`includeIndirect` 含全部间接后代 |
| `dotnetdebugger_interface_usage` | `assembly` + `typeName`（须为接口）必填，`includeIndirect` 默认 false，`lines` | 实现者 + 调用点 + 签名引用组合视图；非接口提示用 `hierarchy` |
| `dotnetdebugger_generic_instantiations` | `assembly` + `typeName` 必填，`lines` | 签名中 / 方法体中的两段实例化；`typeName` 可带/不带 `` `1``，短名亦命中 |

### `dotnetdebugger_dependencies` / `dotnetdebugger_call_edges`

| 工具 | 参数 | 说明 |
| ---- | ---- | ---- |
| `dotnetdebugger_dependencies` | `assembly` + `typeName` 必填，`includeExternal` 默认 false，`lines` | 签名引用内部类型及反向引用；外部格式 `全名 [程序集名]` |
| `dotnetdebugger_call_edges` | `assembly` 必填，`typeName`（`token` 模式可不填）+ `token`/`includeExternal`/`lines` | 类型级双向调用；`token` 模式反向输出 `类型::成员` 调用点行 |

### `dotnetdebugger_search_literals` / `dotnetdebugger_field_access` / `dotnetdebugger_assembly_info` / `dotnetdebugger_cache_stats`

| 工具 | 参数 | 说明 |
| ---- | ---- | ---- |
| `dotnetdebugger_search_literals` | `assembly` + `search` 必填，`typeName?` + `includeCompilerGenerated?` + `lines` | 字符串字面量反查，忽略大小写；输出 `类型::成员 字符串值 token`。默认跳过编译器生成类型；`includeCompilerGenerated=true` 含 async 状态机/lambda 闭包里的字面量 |
| `dotnetdebugger_field_access` | `assembly` 必填，`typeName?` + `fieldName`/`fieldToken` + `lines` | 读/写/取地址三段来源，空段 `（无）`；`fieldToken` 为 `0x04` 开头 |
| `dotnetdebugger_assembly_info` | `assembly` 必填，`lines` | 程序集概览（元数据秒回） |
| `dotnetdebugger_cache_stats` | 仅 `lines` | 无 `assembly` 参数；按占用降序列条目 |

> 以上未找到类型时均附相近类型名提示；除 `cache_stats` 外结果均可缓存，命中时头部标注。

### `dotnetdebugger_call_sequence`

| 参数 | 说明 | 必填 | 默认 |
| ---- | ---- | ---- | ---- |
| `assembly` | 目标程序集路径 | 是 | — |
| `typeName` | 起始方法所属类型（提供 `token` 时可不填） | 否 | — |
| `memberName` | 起始方法名子串，忽略大小写（多匹配先返 `#MEMBER` 清单） | 否 | — |
| `token` | 起始方法 token，提供时忽略 `memberName` | 否 | — |
| `includeExternal` | 保留并展开跨程序集外部调用 | 否 | false |
| `lines` | 行号范围 | 否 | — |
| `timeoutSeconds` | 超时秒数 | 否 | 30 |

序列行带内部成员 token；被调内部成员超 20 个仅返签名清单。

### 动态调试工具（`dotnetdebugger_debug_launch` / `debug_wait` / `debug_output` / `debug_run_to` / `debug_processes` 等）

| 工具 | 参数 | 说明 |
| ---- | ---- | ---- |
| `debug_launch` | `commandLine`（必填） | 目标可执行文件路径（可含参数，如 `DebugTarget.exe 3 8`） |
| | `timeoutSeconds` | 等待目标 CLR 启动秒数上限，默认 30 |
| | `workingDirectory` | 目标进程工作目录，默认空=目标 exe 所在目录（对齐手动启动 exe，目标产物写自己目录）。可显式传目录覆盖；Web 应用等以工作目录定位 appsettings/静态资源的目标应传其 bin 或 publish 目录 |
| | `environment` | 附加环境变量，KEY=VALUE 多行或分号分隔（如 `ASPNETCORE_ENVIRONMENT=Development;MY_KEY=1`），默认空=继承 server 环境 |
| `debug_attach` | `processId`（必填） | 目标进程 id（用 `debug_processes` 查） |
| `debug_wait` | `contextLines` | 停点上下文行数预算，默认 100，0=不附。返回含目标 pid、会话状态（Attaching=进程冻结在 Main 前可设断点后 continue 放行）、最近停点；进程已退出时附退出码（launch 会话）；attach 会话且进程在跑时提示「已附加成功、进程独立运行」 |
| `debug_timeline` | `lines` / `contains` / `kind` | 取最近 N 条（默认 100，范围 1-1000）/ 子串过滤（忽略大小写）/ 按源筛选：all/log/act/bp/step/exc/skip/trc/state/engine。返回三源统一时间行（`[HH:mm:ss.fff] tag 内容`）与头部总量/时间范围 |
| `debug_step` | `kind` | into/over/out，默认 over。返回「已提交 step 命令」——用 `debug_wait` 等停（通常瞬时）Stopped。停在编译器生成的 async 状态机帧时返回附行断点引导（断还原源码的 await 行） |
| `debug_output` | `lines` | 返回最近行数，默认 50，范围 1-2000 |
| | `contains` | 只返回含该子串的行（忽略大小写），默认空=全部。高频日志下筛关键行（如 `contains=Now listening` / `contains=error`） |
| `debug_wait` | `waitSeconds` / `outputLines` / `outputFilter` / `contextLines` | 等停秒数（默认 0=立即返回会话状态；>0 等待）/ 附输出行数（默认 20，0=不附）/ 附输出只留含该子串的行 / 停点上下文预算 |
| `debug_processes` | `contains` | 进程名子串过滤，忽略大小写；缺省空=全部。进程名排序，当前会话目标行标注「← 当前会话」，超 100 条截断提示用 contains。存在当前会话目标时，其 .NET 子孙进程（dbgshim 探测到 CLR 的子/孙进程链）行尾标注「← 会话目标(X) 的子进程/第N代孙进程（父 Y）」，返回尾部附切换引导——**单活动会话**：业务代码跑在子进程时需停当前会话（debug_session(action=disconnect)/停断点）后 `debug_attach <childPid>` 单独调试；子进程自身输出不在 debug_output 捕获范围（launch 只捕获父进程 stdout/stderr） |
| `debug_breakpoint` | `action=set`(默认)/`list`/`remove`/`clear`；`moduleName`+`token`+`ilOffset` / `typeName`+`memberName` / `typeName`+`line` / `sourcePath`+`line` | 四种定位方式；`typeName`+`memberName` 按类型内方法名子串定位（唯一命中即设断点，多方法匹配返回 `#MEMBER` 清单，属性/事件/字段成员提示）；`sourcePath`+`line` 模块未加载/未命中时登记延迟项（模块加载后自动按 PDB 解析绑定）；可选 `hitCount`、`mode`（stop/trace）、`condition`（P6 子集表达式，为真才停/记）；同一 `(模块, token, IL offset)` 重复设置会替换旧断点（不产生同址多断点）。token 方式的 `ilOffset` 须落在 IL 指令边界（否则中文提示须用视图行或入口 0） |
| `debug_run_to` | `typeName`+`line` / `typeName`+`memberName` | 运行到目标位置后停下（对标 VS Run to Cursor）：设一次性临时断点 + 继续运行，命中即停且**自动移除**临时断点。`typeName` 必填，`line`（decompile 输出行号）或 `memberName` 二选一，`moduleName` 可省；`timeoutSeconds` 等待命中上限（默认 30）。超时/命中其它断点/进程退出都返回提示并清理临时断点。只对「目标会被自然执行到」有效 |
| `debug_object` | `path`（必填）+ `depth` + `limit` + `threadId` | **对象结构受控递归下钻（D1）**：`path` 同 `debug_evaluate`（如 `order.Customer`、`$exception.InnerException`，根=栈顶帧局部/参数名 + 字段/下标）；`depth` 递归层数（默认 2，范围 1-6）、`limit` 每层字段/元素上限（默认 32，范围 1-128）；同路径环输出 `<cyclic>` 占位不再下钻；标量/字符串/null 目标返回中文「不是对象/数组」提示。缺省 `threadId=0` 用最近停点线程 |
| `debug_set` | `path`（必填）+ `value`（必填）+ `threadId` | **停点现场改写**：`path` 同 `debug_evaluate`（如 `scores[2]`、`b.A`、`i`、`cfg.Current`，根=栈顶帧局部/参数名，缺省 `threadId=0` 用最近停点线程）；`value` 支持 `null`（引用置空）/ `true`/`false` / 数字（**无符号 `0x` 十六进制**或**带符号十进制**整数/小数/科学计数，可带 `m/f/d` 后缀——按目标类型转换：浮点接受小数/后缀、整型拒后缀、**decimal 目标 v1 不支持**（中文降级提示）；**枚举仅底层 GenericValue 形态可写整数值，enum 对象字段 v1 降级**）/ 同帧对象路径（引用重定向，如 `cfg.Backup`）。返回「原值 → 新值」回显。不支持改 readonly/const/静态字段、构造新对象、字符串内容（双引号/单引号文本不在文法内，char 用整数码点写）。**风险：写目标进程内存可能使其崩溃，只改确认的变量；目标引用为 null 时的重定向无类型校验，须保证同型** |
| `debug_frame` | `names` + `threadId` | **按名白名单读取（DB2）**：`names` 逗号分隔白名单（空=全量），精确忽略大小写匹配局部/参数展示名——含 PDB 局部名、元数据参数名、无符号名的 `slotN`、异常停点 `$exception` 伪变量；同名跨作用域（locals/arguments 分节）都返回。**最多 50 项**，超限中文拒绝；白名单未知名在返回尾段列出当前帧可用名（零值反馈不静默）。头部注明白名单命中数。缺省 `threadId=0` 用最近停点线程 |
| `debug_modules` | — | 列出当前调试会话已加载的模块（短名 + 磁盘路径）；确认目标程序集是否已加载（行/成员/源码行断点需模块已加载） |
| `debug_continue` / `debug_session`(`action=disconnect`) / `debug_session(action=terminate)` | `debug_session(action=terminate)` 可选 `exitCode` | 继续执行（异步返回，停点后 `debug_wait` 确认）/ 断开会话（目标继续独立运行）/ 终止目标进程（强制结束并关闭会话，调试/验证收口用） |

### UI 自动化工具参数

| 工具 | 参数 | 说明 |
| ---- | ---- | ---- |
| `ui_find` | `process`（未提供 `instance` 时必填）+ `title` + `text` + `type` + `automationId` + `limit` + `scope` + `depth` + `timeoutSeconds` + `instance` + `tree` + `allRoots` | `process`=pid 或进程名子串；`title`=窗口标题精确匹配；`text`=控件 Name/AutomationId/Text 子串；`type`=类型名；`automationId`=精确匹配；`limit` 默认 50；`instance`=InstanceId 或 pid（多实例必填，发现不代表连接已验证）；`tree`=visual/logical/semantic；`allRoots=true` 枚举全部窗口/Popup/独立根。返回 `[index] … parent/depth/root/tree …` 与 `帧: frameId=N` |
| `ui_hit_test` | `node`（必填）、`x`、`y`、`space`、`timeoutSeconds`、`instance` | 使用 `ui_find` 返回的完整 `instanceId:nodeId`。默认 `space=dip`。`pixels` 使用原生元素图的局部像素。可选 `instance` 须与节点前缀相同。只读，返回当前视觉根和命中结果。 |
| `ui_wheel_event` | `node`、`expectedHit`（均必填）、`x`、`y`、`deltaX`、`deltaY`、`space`、`timeoutSeconds`、`instance` | `node` 为坐标锚点，`expectedHit` 是同实例中预期实际命中的节点。两个 Delta 默认均为 0，范围为 `[-100, 100]`，至少一个非零。命中变化时返回 `Rejected`。 |
| `ui_action` | `node` 或 `process`/`instance` 与 `index`/`frameId`/`name`/`type`，`verb`（必填）、`direction`、`lines`、`windowstate`、`commandName`、`allowForegroundChange`、`timeoutSeconds` | `node` 可附同一完整 `instance`。使用 `index` 必须同时传 `frameId`。执行结果包含目标与机制，直接 Command 还报告 `ExecuteReturned` 阶段。可能改变真实前台或键盘焦点的操作需 `allowForegroundChange=true`。 |
| `ui_input` | `process`（未提供 `instance` 时必填）+ `value` + `index` + `name` + `type` + `frameId` + `commit` + `instance` + `timeoutSeconds` | **空字符串=清空输入框**；**使用 index 必须同时传 frameId**；写框架属性并 `UpdateSource()`（不激活窗口）；`commit=false` 只写不提交。返回 `结果: <Outcome>` |
| `ui_get` | `process`（未提供 `instance` 时必填）+ `what`（必填）+ `index` + `name` + `type` + `frameId` + `instance` + `timeoutSeconds` | `what`=value/name/toggle/selected/expandstate/rangevalue/enabled/offscreen/rect/helptext/binding。值来自框架公开 API。 |
| `ui_wait` | `process`（未提供 `instance` 时必填）+ `condition` + `automationId` + `name` + `text` + `type` + `property` + `value` + `timeoutSeconds` + `instance` | `condition=present/absent/equals/changed`；定位字段精确匹配并按「与」组合；`absent` 仅完整扫描的零匹配成立，`changed` 固定首次唯一匹配节点与真实基线；属性比较限 IsEnabled/IsVisible/IsChecked/Text/Value。 |
| `ui_runtime_logs` | `action=query/start/stop` + `instance`；查询可加 `sinceUtc` + `after` + `limit` + `level` + `category` + `source` + `text` | 读取实例内有界框架日志历史；默认每页 25、最多 100。只有实际送达公开框架日志通道的记录可见；启停缺口和历史淘汰边界会显式返回。 |
| `ui_datacontext` | `node`（必填）+ `timeoutSeconds` + `instance` | 读控件与父级 DataContext 证据（只读、不调用业务 getter）；输出含对象引用供 `ui_object_read`/`ui_object_inspect` 下钻 |
| `ui_object_inspect` | `node` + `reference`（二选一必填）+ `kind` + `offset` + `limit` + `timeoutSeconds` + `instance` | `kind` 默认 `all`；`offset` 默认 0、`limit` 默认 25（1-100）；默认非求值；引用只归属产出实例 |
| `ui_object_read` | `reference`（必填）+ `path` + `field` + `offset` + `limit` + `timeoutSeconds` + `instance` | 提供 `path` 或 `field` 读取成员，省略两者并显式传 `offset` 分页读取根集合。`offset` 默认 -1，`limit` 默认 25 |
| `ui_object_watch` | `node` + `reference`（二选一必填）+ `kind` + `property` + `durationMilliseconds` + `timeoutSeconds` + `instance` | `kind` 默认 `property`，可提供 `property` 过滤。时长默认 2000 毫秒（100–15000），`timeoutSeconds` 默认 0（自动） |
| `ui_command_inspect` | `node` + `reference`（二选一必填）+ `name` + `parameterMode` + `parameterReference` + `scalar` + `canExecute` + `prepareExecution` + `timeoutSeconds` + `instance` | `parameterMode` 默认 `auto`；`reference` 配 `parameterReference`、`string` 配 `scalar`（允许显式空字符串），其余模式不携带参数值；`canExecute`/`prepareExecution` 默认 false（非求值）；多槽须 `name` 选定后才可求值/准备；显式求值/准备与 WPF 按 `name` 主动查询会执行应用代码（可能有业务副作用） |
| `ui_command_execute` | `ticket`（必填）+ `instance`（必填）+ `timeoutSeconds` | 票据格式 `32hex:command:32hex`（前缀=产出实例），约 1 分钟有效、同一张只消费一次；票据不写日志；`TicketUnavailable` 只确认本次没有调用 `Execute`、不判断此前请求结果；新票据是新的业务执行、不幂等；`OutcomeUnknown` 不重试、不自动重签再执行 |

> 输出捕获仅 `debug_launch` 会话可用（attach 已运行进程无法重定向）；缓冲保留最近 2000 行，被高频日志淹没时用 `contains` 筛关键行。

## 使用示例

在 opencode 对话中直接提出：

**初探程序集**

- > 查看 `bin/Debug/MyApp.dll` 的程序集概览，先摸清引用与类型构成
- > 列出 `bin/Debug/MyApp.dll` 中的所有 class / `csi` 三类

**定位类型与成员**

- > 反编译 `MyApp.Program` / 搜索 `Main` 成员并反编译 / 跨程序集搜索 `Parse`
- > 列出 `MyApp.Program` 的成员签名（API 地图），取行尾 token 反编译单个成员
- > 用 `signature`/`#MEMBER` 行尾的 `0x06` token 反汇编某个方法的方法体 IL（`dotnetdebugger_decompile_il`——async 状态机等编译器生成类型 C# 反编译失败/难读时的兜底）
- > 按行拉取 `MyApp.Program` 第 200-400 行

**继承与引用**

- > 查看 `MyApp.Program` 的基类链、接口与继承者（含间接后代 `includeIndirect=true`）
- > 查询 `MyApp.Program` 的签名引用与反向引用（含外部 `includeExternal=true`）
- > 查询 `MyApp.IWorker` 的实现者与调用点（含间接实现者）

**调用关系**

- > 查询 `MyApp.Program` 的方法体调用了哪些类型 / 哪些类型调用了它（含外部）
- > 查询哪些方法调用了 `MyApp.Program.Parse`（先 `signature` 取 token，再 `dotnetdebugger_call_edges token=...`）
- > 追踪 `MyApp.Program.Parse` 的正向调用序列并反编译被调成员（`dotnetdebugger_call_sequence`，`includeExternal=true` 展开同目录/NuGet 可解析的外部调用）

**搜索与字段**

- > 按字符串 `配置Key` / `order by` 反查成员（可限 `typeName`）
- > 追踪字段 `_count` 的读写点（`fieldName` 或先 `signature` 取 `0x04…` 用 `fieldToken`）
- > 查询泛型 `GenericBox` 的具体实例化使用点（`GenericBox` 或 ``GenericBox`1`` 均可）

**写盘与缓存**

- > 反编译 `bin/Debug/MyApp.dll` 到 `src`（全量 / 指定多类型 / 项目形式嵌套目录）
- > 查看缓存占用与命中率（`dotnetdebugger_cache_stats`）

**动态调试：停点改值闭环（W1 debug_set）**

- > 启动 `DebugTarget.exe` 并断点停在某方法入口 → `dotnetdebugger_debug_set` `path=h.N` `value=99` → 返回「路径 h.N 已改：原值 5 → 新值 99」→ `debug_continue` 观察输出出现 `N=99`——「把 X 改成 Y 再跑，看是否复现/消失」的二分定位实验闭环
- > 引用重定向：`debug_set path=cfg.Current value=cfg.Backup`（指向同帧另一对象）；引用置空：`debug_set path=cfg.Current value=null`。**改值有崩目标进程风险，先 `debug_evaluate` 复核当前值再改，改完 `debug_continue` 观察**。边界提醒：数字用无符号 `0x` 十六进制或带符号十进制；小数/后缀适用于 float/double 目标（整型拒小数/后缀）；**decimal 字段目标 v1 不支持写**（如 `order.Total`，引擎给中文降级提示）；枚举仅底层 GenericValue 形态可写整数值、enum 对象字段 v1 降级；目标引用当前为 null 时重定向无类型校验（无 deref 可比对），须保证源与目标同型

**UI 自动化驱动业务操作（WPF/Avalonia 运行时 Agent）**

- > 目标 WPF/Avalonia 应用接入 Agent 后，`ui_instances` 发现实例，`ui_find process=MyApp text=手动 type=Button` 定位按钮，再用返回的序号和帧号执行 `ui_action process=MyApp index=3 frameId=… verb=invoke`。先启动只读等待以观察「手动→自动」的状态迁移，或在操作后用 `ui_get` 检查当前值；如果另设了 CLR 断点，使用 `debug_wait` 和 `debug_frame` 查停点。
- > 按控件能力选动词。复选框用 `toggle`，列表、树或页签项用 `select`，滚动容器用 `scroll`，派发 Click 路由事件用 `raise-click`，运行命令用 `command`（多命令槽配 `commandName`）。写文本框或滑块的属性用 `ui_input value=…`。用 `ui_get` 或 `ui_wait` 核验结果。副作用请求得到 `OutcomeUnknown` 时先查实际状态。

## 第三方组件

本项目直接依赖的上游开源项目（完整第三方组件清单见宿主包内 `THIRD_PARTY_NOTICES.md`）：

| 组件 | 用途 | 来源 / 许可证 |
|---|---|---|
| ICSharpCode.Decompiler | 反编译引擎 | [ILSpy](https://github.com/icsharpcode/ilspy)（MIT） |
| Avalonia | Avalonia 运行时 Agent（`SharpSight.Agent.Avalonia`）的编译引用（`PrivateAssets`，目标项目自行引用、不随包分发） | [Avalonia](https://github.com/AvaloniaUI/Avalonia)（MIT） |
| ClrDebug | ICorDebug 调试封装 | [NuGet: ClrDebug](https://www.nuget.org/packages/ClrDebug) |
| Microsoft.Diagnostics.DbgShim.win-x64 | 调试启动器（dbgshim） | [dotnet/diagnostics](https://github.com/dotnet/diagnostics)（MIT） |
| ModelContextProtocol | MCP C# SDK | [csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk)（Apache-2.0，2.4.1；完整分发声明见随包 `THIRD_PARTY_NOTICES.md`） |
| McMaster.Extensions.Hosting.CommandLine | CLI 参数解析 | [CommandLineUtils](https://github.com/natemcmaster/CommandLineUtils)（Apache-2.0） |

## License

MIT

