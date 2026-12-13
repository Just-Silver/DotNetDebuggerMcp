<!-- 职责：记录运行时绑定诊断的公共证据边界、历史采集和调用生命周期；不写：阶段实跑统计或发布计划。 -->
# 运行时绑定诊断

本页记录 Binding 查询、采集及更新行为。已读取的绑定证据可以在宿主运行期间通过 `runtime_history` 复查。[当前架构](architecture-current.md)

## 历史错误与当前状态

`ui_binding_errors(action=start, instance=…)` 在目标应用运行时开始采集。默认 `action=query` 读取已保留的记录和通道状态。`action=stop` 停止采集，保留该实例的历史。几次启停之间可能有采集缺口。Agent 重启后使用新的实例标识及游标。`ui_binding_inspect` 读取当前绑定，历史记录中的路径、目标和失败位置以发生时为准。旧错误可能已经修复，旧节点也可能已离开控件树。

历史最多保留 256 个聚合条目。重复错误保留记录 ID、累计次数与首次时间，并更新最近发生时间和游标。增量查询将返回发生过新变化的聚合条目，每条的次数为该记录保留期间累计次数。翻页用 `NextCursor`，保持实例及筛选一致。`EvictedThrough` 记录已淘汰条目的最新游标，较早的游标会收到历史不完整提示。时间筛选对记录的最近发生时间生效。

WPF 使用 `PresentationTraceSources.DataBindingSource`，采集应用的 trace 通道实际发出的 Warning/Error/Critical，沿用其配置及等级。绑定启用 `NotifyOnValidationError` 时还可由公开 `Validation.Error` 捕获新增验证错误，并在有结构证据时关联目标和路径。trace 发出条件及等级由框架和应用控制。Agent 使用现有配置，保持 `Refresh()` 和 `BindingDiagnostics.BindingFailed` 的订阅由应用管理。后者的首个订阅会消费一次框架已缓存的事件，并且依赖可视诊断配置。

Avalonia 使用公开的 `Logger.Sink` 与 `ILogSink`，采集 Binding 区域的框架错误。安装时应避开应用修改全局 sink 的时段。该属性没有原子替换与变更订阅，应用可自行替换 sink。采集器检查可观测的安装状态，不会自行抢回日志槽。应用仍按原 sink 的等级判断获得日志。透传给原 sink 的日志由应用自己的策略管理，Agent 历史只保存框架结构字段、稳定原因类别，以及框架公开日志模板已给出的路径与失败位置（含索引器/选择器片段，仅受长度上限约束，不额外读取或执行 getter）；message 原文、异常消息和读到的应用值绝不入库。

需要观察更广的框架公开日志事件时，使用 [`ui_runtime_logs`](runtime-logs.md)；其覆盖范围由实际送达的日志通道决定，与本页的 Binding 专项历史用途不同。

## 属性检查和主动执行

仅关心属性系统优先级、且需要避免 WPF 延迟值求值时，使用 `ui_property_source`。它提供框架来源标记及安全可读的值。[UI 深度诊断](runtime-ui-diagnostics.md#属性来源)

默认读取框架诊断 API 提供的状态。WPF 启用 `readSourceValue` 后可能调用实际绑定源的公开 getter。两框架都支持显式提供 `dataContextPath`，在目标应用 UI 线程同步逐段调用公开 getter 或索引器，返回 DataContext 候选读数。敏感路径在调用首段 getter 前屏蔽，异常仅报告失败段与类型。getter 和索引器可能耗时或改变业务状态。超时或取消可以结束等待，已经开始的读取仍可能完成。收到 `OutcomeUnknown` 后先核实应用状态，再决定是否重试。

显式 `ui_binding_update` 具有业务副作用，需要有效的目标节点及所在根。返回 `Dispatched` 后，通过源值、目标最终值及验证状态分别确认效果。更新失败沿用应用异常统一口径：带异常类型与框架消息，被业务代码覆写的 Message getter 不调用（显式 Getter 边界），不因绑定路径单独吞掉消息。`ui_property_watch` 返回有界变化样本和独立退订状态。`PendingDispatcher` 表示等待框架 UI 线程退订。确认退订或确认 Dispatcher 已终止后才归还名额，同一 Dispatcher 上重启 Agent 仍共享四个观察名额。
