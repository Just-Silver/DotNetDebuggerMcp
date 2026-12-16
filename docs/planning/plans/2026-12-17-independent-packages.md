<!-- 职责：记录独立发版实施与验收步骤；不写：日常发布操作。 -->
# 四包独立发版实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**目标** 只上传升版包，复用未升版包的正式产物。按[设计](../specs/2026-12-17-independent-packages.md)使用 PowerShell、Git、NuGet 与 GitHub Actions，保持日常构建和 IPC 不变。

### Task 1: 版本判定、组包及上传边界

- [ ] 用 `pwsh -File tests/release-packages.tests.ps1` 验证宿主单发、适配器单发、混合、未升版源码、版本回退与重试，先确认旧流程无法满足。
- [ ] 在 `scripts/prepare-release.ps1` 分离复用、新包、同提交恢复。修改 `.github/workflows/build.yml` 只推待发包，只附本批版本。
- [ ] 更新根 `AGENTS.md`、`docs/development.md`、路线和架构说明。撤销暂停发版中两个未改动适配器的预升版，核对说明与实际版本。
- [ ] 运行脚本回归、工作流检查、真实包内容审计和隔离安装，验证不同来源提交、错误依赖、旧适配器与新 Core 的组合。
- [ ] 独立验收与复审后核对差异，不触发远程发布。
