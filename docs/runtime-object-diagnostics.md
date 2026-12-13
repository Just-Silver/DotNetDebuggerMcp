<!-- 职责：说明运行时对象、Command 与 CLR 源码关联的调用契约；不写：阶段验收统计与开发过程。 -->
# 运行时对象诊断

从 `ui_find` 的节点调用 `ui_datacontext`，可取得控件自身、当前 DataContext 和父级对照。来源按框架公开的值优先级报告，父子对象相同只证明引用相同。控件当前 DataContext 与某条 Binding 的实际 Source 分别检查。缺少来源或父级证据时返回 `Unknown`。 [运行时绑定诊断](runtime-binding-diagnostics.md)

`ui_object_inspect` 可基于节点或对象引用列出类型、公开成员、通知接口与候选操作入口。发现成员使用 CLR 元数据。自定义控件的公开方法和事件是进一步分析的入口，其名称无法证明可执行性或与输入事件链等价。

对象引用形如 `instanceId:object:id`。注册表按实际实例保存弱引用，对象被收集、引用被撤销或实例重启后，旧引用失效。节点引用、对象引用、CLR 调试句柄和内存地址各自使用独立的标识体系。查询历史时看到的是采集时的引用，操作前按当前实例重新查找目标。

`ui_object_read` 用于明确读取指定路径、公开实例字段或集合页。属性与索引器可能执行应用代码。读取在目标应用 Dispatcher 上执行，已经进入的业务代码可能持续到其自行返回。对象图按页和路径探索，集合分页是实时读数，集合变化可改变后续页。业务异常只报告类型及可定位的读取段。

`ui_object_watch` 可观察属性和集合通知，也可观察控件的 DataContext 变化。订阅占用共享 Dispatcher 名额，退订失败会保留清理所有权。通知携带的线程与时间表示事件发生现场。`INotifyPropertyChanged` 通常只包含名称，旧值和新值只有在事件直接提供可信证据时才报告。[开发规范](development.md#支持范围与证据)

## Command

对象成员中的 Command 属性是候选。`ui_command_inspect` 可检查框架已确认的控件命令槽，或已读取的 `ICommand` 引用。它能显式调用 `CanExecute`，也能独立准备一次性执行票据。`CanExecute` 可以改变业务状态，返回 `false` 表示命令拒绝。WPF `RoutedCommand` 需要有证据的路由目标，独立引用缺少该目标时返回 `TargetUnsupported`。普通独立 `ICommand` 引用可在没有 UI 控件关联时执行。

WPF 默认发现和仅指定 `name` 都不会调用自定义命令 Getter。按 `name` 主动查询或准备时可以读取一次。消费票据时会在 `CanExecute` 前后各重读一次，以核对当前命令、参数与路由目标。每次进入 Getter 前都会检查请求是否有效以及控件是否仍在原根。抛错的 Getter 本次不重试。已经开始的 Getter 可以在调用方停止等待后继续运行，且可能改变应用状态。请求在 Dispatcher 开始前结束即没有调用业务代码。若 `Execute` 未调用，仍须考虑此前 Getter 和 `CanExecute` 可能产生的副作用。

节点命令的主动查询、准备与消费均需有效 UI 根。WPF 同时检查实际路由目标的 `PresentationSource`，Avalonia 检查当前 `TopLevel` 及其平台实现。控件或路由目标尚未呈现、脱离有效根，或与准备时相比迁移到其他根，都会阻止调用 `Execute`；恢复有效根后再查找和准备。`CanExecute` 后还会核对关联和根。`ui_action command` 也会在查询前和执行前校验目标。根和命令关联按检查时的身份比较。同一对象重新挂到同一根、且命令、参数、路由目标等关联仍匹配时，旧票据仍可消费。两个检查点之间发生并恢复的变化没有历史保证。

票据只在同一 Agent 中有效一分钟，每张只准消费一次。`TicketUnavailable` 只证明本次消费未调用 `Execute`，先前请求是否执行仍需独立核验。新票据没有业务幂等性。遇到 `OutcomeUnknown`，先独立确认业务状态，禁止自动重新签发并执行。用户指定的 `none` 和 `null` 分别记录调用意图，`ICommand` 接口实际接收的参数均为 `null`。

`ExecuteReturned` 确认 `ICommand.Execute` 已返回。WPF 的 `CommandBinding` 在调用 `Executed` 处理程序前还可以进行一次框架内部的 `CanExecute` 检查。用绑定、显式读值或变化观察确认关心的业务状态。异步完成需要独立的可观察状态，真实控件输入还可能有命令之外的应用事件。命令执行使用实际约定的参数，调用者应按业务影响选择是否执行。

`CanExecute` 或 `Execute` 抛出应用异常时，票据执行结果、`CanExecute` 查询结果与 `ui_action command` 的失败都同时给出异常类型和有界消息（超出上限截断）。消息只在异常的 `Message` 仍是框架 `Exception` 实现时读取；应用覆写的 `Message` getter 属于业务代码，读取它会隐式执行应用代码，因此一律不调用、只报类型。

## CLR 与反编译

代码身份使用运行时程序集、模块 MVID 与定义 token。宿主为根对象类型及命令实现核对磁盘 PE 的模块和定义。普通成员行给出成员自身的程序集、MVID 与 token，调用者可据此匹配 CLR 模块或另行核验磁盘文件。加载上下文不同的模块可共享同一份代码定义。动态程序集、缺失的磁盘文件及编译器生成方法缺少源码映射时，保留可核对的身份。CLR 调试使用独立会话与停点。
