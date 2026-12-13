<!-- 职责：Startup Hook 工作约束和验证入口；不写：版本适配实现细节或测试历史。 -->
# SharpSight.Agent.StartupHook

- 仅实现启动授权、框架探测和加载，不复制框架 Agent 能力。不独立公开发包。
- 不创建目标框架 Dispatcher，不阻塞目标业务启动，不将框架资产带入宿主正常加载路径。改加载或分发前读 [自动接入设计](../../docs/planning/specs/2026-12-08-startup-hook-design.md)。
- 验证宿主 build、publish、pack、隔离 tool install 后的布局，并对不引用 Agent 的真实目标验证业务结果。
