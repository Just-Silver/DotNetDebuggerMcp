<!-- 职责：定义运行时 Agent（WPF/Avalonia 进程内注入）的架构、协议、能力边界与验收口径；不写：逐任务实施步骤（见 plans/）、历史调研（见 research/）。 -->

> **D35 取代（2026-12-07）**：本文 §4.1「未命中走 UIA」、§5「`SharpSight.Capture` 保持独立可用/失败回退」及 §7/§9 中涉及外部 UIA、物理输入、桌面/显示器/外部窗口截图的部分，已由 D35 收敛为 WPF/Avalonia Agent-only。正文保留为 D34 设计记录，不回写；现状以 `decisions.md` D35 与工具目录为准。

# 运行时 Agent 架构设计（WPF / Avalonia）

> 状态：已按本机实测验证可行性，进入实施。
> 日期：2026-12-07。
> 相关：决策 D34（废弃 RDP Child Session）、`research/07-desktop-isolation-options.md`、`research/08-rdp-child-session-spike.md`。

## 1. 目标与验收口径

让 Agent 直接操作**正在运行**的 WPF / Avalonia 应用：读视觉/逻辑树、读写属性与绑定、执行命令、触发事件、读取状态、原生截图，**不移动用户光标、不注入系统键鼠、不切换前台窗口**。

验收口径：

1. 操作期间 `GetForegroundWindow()`、`GetCursorPos()` 不变（`windowstate=normal` 等显式窗口操作除外，需在结果中说明）。
2. WPF `UpdateSourceTrigger=LostFocus` 的绑定能在不抢焦点的情况下提交到 ViewModel。
3. 自定义控件、无 AutomationPeer 控件、命令/事件能真实触发；不以“直接改属性”冒充交互。
4. 窗口被遮挡、非前台、最小化时仍能截到真实内容的图。
5. 多实例不串线；应用退出/重启后能重新发现。
6. CLR 调试暂停目标进程时，UI 工具快速返回明确限制，不无限等待、不擅自继续进程。
7. 未注入 Agent 的应用继续走现有外部 UIA 能力。

## 2. 已实测的可行性证据（2026-12-07，本机）

两个独立 spike 程序（WPF net10.0-windows；Avalonia 12.2.1 net10.0-windows）均在目标窗口 `ShowActivated=false`、非前台状态下执行：

| 验证项 | WPF 结果 | Avalonia 结果 |
|---|---|---|
| 写 TextBox + 手动 `BindingExpression.UpdateSource()` | ViewModel 收到新值；`IsKeyboardFocused=False`、`Window.IsActive=False` | 同左 |
| `ButtonAutomationPeer` Invoke | Click 与 ICommand 均触发（需让 Dispatcher 处理队列） | 同左 |
| 自定义控件路由指针事件 | `MouseLeftButtonDown` 计数 +1 | `PointerPressed` 计数 +1 |
| 非前台截图 | `RenderTargetBitmap` 480×320，非透明样本 8236/9600，10 色 | 480×320，9600/9600，34 色 |
| **最小化截图** | 同上，内容一致 | 同上，内容一致 |
| 过程中 `GetForegroundWindow`/`GetCursorPos` | 不变 | 不变 |
| `WindowState=Normal` 还原最小化窗口 | 不变 | **前台被抢**（Avalonia 平台行为） |

结论：进程内自动化与原生渲染满足“零系统输入、非前台、最小化截图”的目标；`windowstate=normal` 是已知的显式例外。

## 3. 架构

```
MCP host (DotNetDebuggerMcp)
  └─ SharpSight.Agent.Core  (协议 / 发现 / 命名管道客户端)
        ⇅  local named pipe (CurrentUserOnly + 随机 token)
 目标进程
  ├─ SharpSight.Agent.Wpf      (net8.0-windows, UseWPF)
  └─ SharpSight.Agent.Avalonia (net8.0, Avalonia 12.x)
```

- **Agent 在目标进程内监听**（而非 Agent 外连）：MCP host 作为客户端按需连接，天然支持多实例发现。
- **通信**：命名管道 `sharpsight.agent.<pid>`，`PipeOptions.CurrentUserOnly`；每次启动生成 32 字节随机 token，写入发现文件。
- **发现**：`%LOCALAPPDATA%\SharpSight\Agent\instances\<pid>.json`（可用 `SHARPSIGHT_AGENT_DIR` 覆盖）。文件含 pid、进程名、启动时间、管道名、token、框架/版本、主窗口标题、能力列表。读取时校验进程仍存活且启动时间一致，清理陈旧文件。
- **UI 线程**：所有树/属性/动作/截图请求经框架 Dispatcher 串行执行；Core 负责超时，不阻塞 UI 线程等待。
- **协议**：UTF-8 JSON，一行一个消息；首个消息为 `hello`（token + 协议版本），之后 `{method, params}` → `{ok, result|error}`。错误为中文文本。
- **生命周期**：应用退出时删除发现文件；host 连接失败/超时即丢弃连接，下次调用重新发现。重启后 pid/token 变化，旧节点句柄失效并提示重新 `ui_find`。

## 4. 工具面

保留 `ui_find` / `ui_action` / `ui_input` / `ui_get` / `ui_wait`，新增 `instance` 可选参数与 `ui_instances` 列表工具。

### 4.1 选择目标

- `process`：pid 或进程名子串（保持现状）。
- `instance`：pid 或发现文件的短标识；多实例歧义时返回候选清单，要求显式指定。
- 命中已注入 Agent → 走 Agent；未命中 → 走现有外部 UIA。**已注入应用调用失败时不得静默回退到 UIA**。

### 4.2 节点与动作

- 节点 ID 由 Agent 维护（弱引用，不阻止 GC）；host 的 `index` 映射到上一次 `ui_find` 的节点 ID，`frameId` 做旧帧护栏。`Rect` 输出为**相对目标窗口的设备像素**（DIP × 框架 DPI/RenderScaling），与原生截图像素坐标一致。
- `ui_action` 动词保留并扩展 `command`：
  - `invoke/toggle/select/expand/collapse/scroll/scrollintoview`：优先 AutomationPeer provider，其次框架属性/控件 API，最后在进程内合成指针事件；
  - `command`：沿元素向上查找 `ICommandSource`，校验 `CanExecute` 后执行；
  - `focus`：应用内键盘焦点（不主动切前台）；
  - `windowstate`：显式窗口状态操作，结果中标注可能改变前台。
  - `clickPoint=true`：Agent 路径改为进程内指针事件，不再移动系统光标。
- 动作执行后让 Dispatcher/Layout 队列排空，再读取状态；返回实际使用的机制（`peer:IInvokeProvider`、`command`、`synth:pointer` 等），不把“调用成功”等同于“业务状态已变”。

### 4.3 写值与绑定

- 按控件类型写值：`TextBox.Text`、`PasswordBox.Password`、`ComboBox.Text`、`RangeBase.Value`、`IValueProvider.SetValue` 等。
- `commit=true`：找到目标属性的 `BindingExpression` 并调用 `UpdateSource()`（WPF/Avalonia 均为公开 API），**不依赖键盘焦点或失焦**；随后读取校验错误并返回。
- `commit=false`：只写目标值，不提交源。
- 无绑定时明确返回“已写入（无绑定）”。

### 4.4 读取

`value/name/toggle/selected/expandstate/rangevalue/enabled/offscreen/rect/helptext` 保持；新增 `binding`（绑定状态/路径/校验错误）。值输出继续按现有 `SensitiveValueRedactor` 脱敏。

### 4.5 等待

`ui_wait` 由 host 轮询 Agent 的 `find/get`（200ms），保持现有超时语义；Agent 不在等待期间占用 UI 线程。

## 5. 截图

- Agent 使用框架原生离屏渲染：
  - WPF `RenderTargetBitmap.Render(visual)`，DPI 取 `VisualTreeHelper.GetDpi`；
  - Avalonia `RenderTargetBitmap.Render(visual)`，DPI 取 `TopLevel.RenderScaling`。
- 支持窗口、控件、非前台、被遮挡、最小化（已实测）。
- Popup / 独立窗口按各自 TopLevel 根分别捕获。
- **已知缺口**：`HwndHost` / `NativeControlHost` 等原生子表面可能为空白；DirectX/OpenGL 自绘内容取决于框架能否离屏渲染。结果中明确返回 `limitation`，不承诺覆盖全部渲染场景。
- 现有 `SharpSight.Capture`（WGC/GDI/PrintWindow）保持独立可用；`screenshot` 在目标已注入时优先原生捕获，失败或不可用时按现有能力回退并注明来源。

## 6. CLR 调试集成

- 保留全部 `debug_*`、Engine/Session/Decompiler/Client。
- Agent 实例与调试目标按 pid + 启动时间关联。
- 若当前调试会话目标 pid 与该 Agent 一致且状态为 `Stopped`：`ui_*`/原生截图直接返回“目标进程已被调试器暂停，运行时 UI 不可用；请先 debug_continue”，不发起管道调用。**不得自动 continue**。
- 调试器暂停时 Agent 线程同样被冻结，任何已发起的调用按超时返回，连接丢弃；恢复后重新连接。

## 7. 包与注入

- `SharpSight.Agent.Core`（协议/发现/服务端/客户端，无 UI 框架依赖）。
- `SharpSight.Agent.Wpf`：`app.UseSharpSightAgent()`（`Application` 扩展；`[Conditional("DEBUG")]` 可选，默认显式调用）。
- `SharpSight.Agent.Avalonia`：`builder.UseSharpSightAgent()`（`AppBuilder` 扩展）。
- 默认仅显式接入，不改变应用启动/退出；Agent 内部异常只写 stderr/调试输出，不上抛到应用主流程。
- Startup Hook 自动注入作为后续可选能力，首版不实现（收益/风险比不足）。

## 8. 非目标

- WinForms / MAUI / WinUI 的进程内 Agent。
- 远程/局域网连接（仅本机回环）。
- 用进程内 Agent 替代 CLR 调试或反编译。
- 保证所有自绘/原生子表面都能截图。

## 9. 已知限制

1. `windowstate=normal` 在 Avalonia 可能把窗口带到前台（平台行为），结果中标注。
2. 进程内合成事件不经过平台输入管线，少数依赖 `RawInput`/物理键状态/位置二次校验的控件可能不响应；返回明确机制与限制，不回退到系统输入。
3. 目标进程被 CLR 调试暂停时 Agent 无响应，只能超时并提示。
4. Avalonia 11.x 与 12.x 的 API 差异需要兼容层；首版先支持 12.x，11.x 作为后续兼容项。

## 10. 验收

新增 WPF / Avalonia fixture 与 e2e：

- 两个框架均通过包接入；`ui_instances` 可见。
- `ui_find`/`ui_input`（LostFocus 绑定提交）/`ui_action`（peer、command、自定义控件）/`ui_get`/`ui_wait` 全通。
- 操作前后前台窗口与光标不变（显式 windowstate 除外）。
- 遮挡/非前台/最小化截图内容与实际一致。
- 多实例按 pid/instance 正确路由。
- 断点暂停时 UI 工具快速返回限制，继续后可恢复。
- 应用退出/重启后重新发现。
- 现有 CLR 调试、反编译、独立截图与 UIA（WinForms）测试无回归。
