# SharpSight.Agent.Core

框架无关的运行时 Agent 共享层（net8.0，无 WPF/Avalonia/MCP 宿主依赖）。

## 结构

- `AgentProtocol.cs`：协议版本、发现/节点/动作/输入/截图 DTO、`AgentJson`、中文 `AgentException`。
- `AgentDiscovery.cs`：实例发现与进程代次校验；修改文件读写前核对生命周期与并发约束。
- `AgentServer.cs`：每进程命名管道服务端（`CurrentUserOnly` + 32 字节随机 token，固定时间比较）、握手/版本校验、JSON 行请求循环、UI 线程串行执行。**Started 之后取消/失败返回 OutcomeUnknown/Failed（不得暗示未执行）；执行前确认未执行才回 NotExecuted/Expired/Canceled；队列满/重复 Id/非法截止时间立即拒绝；连接空闲、响应写入有超时，未出队请求的 CTS 在取消/断线时释放。**
- `AgentClient.cs`：宿主侧短连接客户端；同 InstanceId 用引用计数的有界 gate 串行（无人持有/等待时回收）。**请求一旦开始写行，未收到可信最终响应就返回 OutcomeUnknown；只有服务端明确 NotExecuted 才可信；异常带请求 Id。**
- `AgentTarget.cs`：`IAgentTarget`（框架适配层）与 `AgentServerOptions`（发现目录/日志/MaxPendingRequests/IdleTimeout/ResponseWriteTimeout/PipeName 测试覆盖）。

## 约束

- 不得引用 WPF/Avalonia 或 `DotNetDebuggerMcp` 宿主。
- 协议改动必须同步客户端/服务端与版本号；不兼容改动递增 `AgentProtocol.Version`。
- 发现文件包含 token：目录依赖当前用户 ACL，管道再加 `CurrentUserOnly`；不得把 token 输出到日志/UI。
- 诊断日志只能走 stderr/调试输出（`AgentServerOptions.Log`），绝不写 stdout。

## 验证

```bash
dotnet build -c Release src/SharpSight.Agent.Core/SharpSight.Agent.Core.csproj
```
