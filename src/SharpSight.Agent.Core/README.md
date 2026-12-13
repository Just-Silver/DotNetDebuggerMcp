# SharpSight.Agent.Core

`SharpSight.Agent.Wpf` / `SharpSight.Agent.Avalonia` 共享的协议、实例发现与命名管道通信层。

通常不需要直接安装本包；安装对应框架的 Agent 包会自动引入。

- 发现目录：`%LOCALAPPDATA%\SharpSight\Agent\instances\<pid>.json`（`SHARPSIGHT_AGENT_DIR` 可覆盖）。
- 管道：`sharpsight.agent.<pid>`，`PipeOptions.CurrentUserOnly` + 每次启动随机 token。
- 协议：UTF-8 JSON，一行一个消息；首个消息为 token/版本握手。
