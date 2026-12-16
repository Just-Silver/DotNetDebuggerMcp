<!-- 职责：记录 2.6.0 接入提示修复的实施计划；不写：运行时接入规范。 -->
# Agent 接入提示修复计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**目标** 让 AI 只凭握手与工具目录就能选择接入方式。

**架构** 只调整宿主面向调用者的文字，沿用现有发现结果和启动诊断。README 负责完整示例。

**技术栈** .NET、MCP stdio、xUnit。需求依据为本次用户提供的 2.6.0 可发现性修复要求，接入示例见 [README](../../../README.md)。

## 约束与审查重点

保留 IPC、工具签名、运行时行为和版本。检查已运行实例、无匹配过滤、初始化失败、Hook 不可用和调试暂停五种情况，避免建议重复启动或将发现等同于连接。

### Task 1: 宿主接入说明与验证

- [ ] 在 `tests/DotNetDebuggerMcp.Tests` 的 `DotNetDebuggerMcpCmdTests`、`AgentCopyGuardTests` 和 `AgentOnlyUiTests` 验证握手、目录、未发现提示。检查 `Assert.Contains("UseSharpSightAgent()", text)`、两个包名、启动工具、无需重启及 `NotExecuted`。
- [ ] 生成夹具，运行 `dotnet test -c Release --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj`，确认缺失说明导致失败。
- [ ] 在 `src/DotNetDebuggerMcp` 的 `Configuration/HandshakeText.cs`、`Tools/Debugger/{UiTools,UiLaunchTool,DebugSessionTool}.cs` 和 `Services/{AgentUi,StartupAgentLaunch}.cs` 补充对应引导，核对截图与 README。
- [ ] Release 构建并重跑宿主测试。通过 stdio 核对 `initialize`、`tools/list`、`ui_instances`，验证未发现仍为未执行，核对失败与暂停分支保留原诊断。
- [ ] 独立验收和审查，核对差异后执行 `git commit -m "补齐运行时 Agent 两种接入方式的 MCP 引导"`，复核提交与工作区。
