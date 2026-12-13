<!-- 职责：记录进程内框架日志采集的调用合同、历史与覆盖边界；不写：阶段验收统计或发布计划。 -->
# 运行时框架日志

`ui_runtime_logs(instance=…, action=query|start|stop)` 查询由 WPF 或 Avalonia 进程内 Agent 实际收到的框架日志。历史归 Agent 实例所有，Agent 重启后实例 ID 与历史游标均变化。`query` 默认读取通道状态和有界历史；`start` 开始观察；`stop` 停止观察但保留历史。启停之间可能存在采集缺口。

## 历史与筛选

实例内最多保存 512 条日志记录，重复内容在保留期间聚合计数并更新最近发生时间。查询默认每页 25 条，最多 100 条；`after` 用于同一实例及筛选条件下增量读取，`nextCursor` 为下一页游标。结果包含当前游标、淘汰边界和 `historyIncomplete`，旧游标落在淘汰边界之前时明确指出历史不完整。可按最低级别、类别、来源、文本和 `sinceUtc` 过滤；级别从 `Verbose` 到 `Fatal` 递增。

记录只保存受界的原始模板/字符串和标量参数、类别、来源类型名及事件号，不为格式化而调用任意对象的 `ToString()`。日志文本仍可能包含敏感或业务自由文本；工具仅提供结构化保护与长度限制，不保证识别所有秘密。

## 框架覆盖边界

WPF 被动挂接公开 `PresentationTraceSources`，记录实际送达的事件级别、事件号和消息。类别采用 `TraceSource.Name`，例如 `System.Windows.Data`。应用保留对 TraceSource 开关、刷新及其他监听器的控制权。应用未启用相关 trace 时没有相应日志。全局锁关闭或宿主移除监听器时，状态会报告 `Limited` 或 `Unavailable`。挂接计数表明可观察的公开源数量。

Avalonia 被动包装 `Logger.Sink` 并沿原消费者链转发。启用判断仍由原 sink 决定；仅实际送达的记录可见。若 `Logger.Sink` 为空，Agent 不安装新 sink，返回 `Unavailable`；应用之后启用 sink 后需再次 `start`。应用替换或包装器无法确认链路时，状态如实返回 `Replaced`/`Unknown`，采集器不会覆盖应用的新 sink 或恢复旧值。

同一个 WPF 加载上下文或 Avalonia 日志包装器只允许一个采集所有者。通道被另一实例占用时返回 `Unavailable`，待占用者停止后可重新尝试 `start`。

状态中的覆盖说明描述可观察通道，不代表应用全部日志，也不构成对未送达事件的判断。需要 Binding 专项错误历史和验证上下文时，使用[运行时绑定诊断](runtime-binding-diagnostics.md)。
