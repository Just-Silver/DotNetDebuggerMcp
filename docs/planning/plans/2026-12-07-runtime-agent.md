<!-- 职责：运行时 Agent 的实施计划与完成状态；不写设计决策理由（见 specs/2026-12-07-runtime-agent-design.md）。 -->

> **D35 补充（2026-12-07）**：下方「已完成」记录的是 D34 阶段；D35 起外部 UIA / `SharpSight.UiAutomation` / `SharpSight.Capture` / 桌面与外部窗口截图按决策移除，UI 与截图收敛为 WPF/Avalonia Agent-only。Phase 00.5/00.6 仅为路线，未实施。

# 运行时 Agent 实施计划（WPF / Avalonia）

> 设计：`docs/planning/specs/2026-12-07-runtime-agent-design.md`
> 决策：D34（RDP Child Session 废弃）；D35（WPF/Avalonia Agent-only 收敛）
> 状态：核心链路已完成并通过本机 e2e；D35 收敛实施中；后续项见文末。

## 已完成

1. **Core 协议与发现**：`src/SharpSight.Agent.Core`
   - 发现文件（`%LOCALAPPDATA%\SharpSight\Agent\instances\<pid>.json`，`SHARPSIGHT_AGENT_DIR` 可覆盖）。
   - 命名管道服务端（`CurrentUserOnly` + 32 字节随机 token，固定时间比较）。
   - JSON 行协议、握手版本校验、超时/断线中文错误、应用退出清理。
2. **WPF Agent**：`src/SharpSight.Agent.Wpf`
   - 视觉树/逻辑树遍历、UIA 风格类型名、AutomationPeer 能力探测、命令槽探测。
   - 动作：invoke/toggle/select/expand/collapse/focus/scroll/scrollintoview/windowstate/command + 进程内指针。
   - 写值 + `BindingExpression.UpdateSource()`（LostFocus 绑定不依赖焦点）、校验错误回显。
   - `RenderTargetBitmap` 原生截图（遮挡/非前台/最小化已实测）。
3. **Avalonia Agent**：`src/SharpSight.Agent.Avalonia`
   - 同一接口的视觉树、AutomationPeer、命令、路由指针、绑定提交与 `RenderTargetBitmap` 截图。
4. **宿主集成**：`src/DotNetDebuggerMcp`
   - `Services/AgentUi`（实例解析、调用、节点快照/全局回退）。
   - `UiTools`：`ui_find`/`ui_action`/`ui_input`/`ui_get`/`ui_wait` 先解析 Agent；新增 `ui_instances`、`instance`、`command`、`commandName`。
   - 已注入应用失败不静默回退 UIA；未注入应用保持原 UIA 路径。
   - `screenshot(mode=window/element)` 优先 Agent 原生截图，失败明确回退通用桌面截图并标注来源。
   - 目标被 CLR 调试器暂停时，`ui_*` 在 host 侧直接返回「请先 debug_continue」（毫秒级，不等待 Agent 管道超时）。
5. **测试与夹具**
   - `WpfBindingSample` 接入 Agent（绑定/命令/自定义控件）。
   - 新增 `AvaloniaSample`（Avalonia 12.2.1）。
   - `RuntimeAgentTests`：两框架全流程、多实例不串线、零前台/光标断言。
   - `NoPhysicalInputGuardTests` 扫描新增 Agent 源码树。
6. **文档/发布**
   - 设计 spec、D34、research 07/08 废弃标记、README/AGENTS/CHANGELOG/ROADMAP。
   - CI pack/push 三个 Agent 包。

## 后续（未完成，按优先级）

- **Phase 00.5：Startup Hook 自动注入（仅路线，未实施）**：零源码/零 csproj/零 NuGet 修改；沿用目标现有目标框架，以经过验证的最低支持版本为基线；优先公开 API；不绑定具体补丁版本、不强制升级/降级目标框架；复用现有 Agent。
- **Phase 00.6：独立虚拟指针/键盘（仅路线，未实施）**：独立于真实设备的虚拟指针/键盘、HitTest、路由、状态与真实设备隔离；多窗口/Popup；自定义 Canvas/节点编辑与源码验收；公开 API 优先，不承诺双框架完整能力，不采用大量私有 API。
- 更完整的绑定诊断（路径/模式/转换器/校验错误明细）与数据模板内节点命名。
- Popup/独立窗口截图的批量组合与坐标映射（当前按各自 TopLevel 单根捕获）。
- 原生子表面（HwndHost/NativeControlHost）截图的明确能力探测与替代方案。
- 多实例选择 UI（`ui_instances` 已提供数据；可选加 `ui_attach`/默认实例配置）。
- 直接 `instanceId + nodeId` 稳定寻址（R2 已评估：可实现但本轮优先修复现有错误，记录为后续方案）。

> **R2（2026-12-07）**：完成 IPC 执行状态保守判定、Dispatcher 取消注册生命周期、UIA 授权统一、index+frameId、截图 instance 寻址、实例缓存有界、输出脱敏/状态保留与 CLR 暂停双框架回归；Phase 00 基础架构验收完成。
