<!-- 职责：说明 UI 深度诊断的实时工具、字段语义及框架边界；不写：实施计划与验收统计。 -->

# UI 深度诊断

从 `ui_find` 取得完整 `node`（`instanceId:nodeId`），每次查询读取该实例的当前附着节点。返回对象中的 `nodeId` 均属于响应首行的实例。可将其与同一个实例前缀组合查询关联节点。重新接入 Agent 后，旧引用失效。目标被宿主 CLR 调试器暂停时，诊断请求不会发送到目标。连接已经开始后的超时或取消可能产生 `OutcomeUnknown`，查询结果随当次请求结束，无跨调用快照。

| 工具 | 查询参数 |
|---|---|
| `ui_layout` | `node`、可选 `timeoutSeconds` |
| `ui_property_source` | `node`、`property`、可选 `timeoutSeconds` |
| `ui_appearance` | `node`、`kind`（`style`、`template` 或 `theme`）、可选 `filter`、`timeoutSeconds` |
| `ui_resource_declarations` | `node`、精确字符串 `key`、可选 `timeoutSeconds` |

## 条件等待

`ui_wait` 在宿主侧轮询 `wait-sample`，Agent 每次 IPC 只执行一次短采样。采样读取现有视觉树、定位字段和指定标量。条件为 `present`、`absent`、`equals` 或 `changed`。定位字段 `automationId`、`name`、`text`、`type` 逐项精确匹配并按「与」组合，至少提供一个字段。`equals` 和 `changed` 需要 `property`。

`IsEnabled` 和 `IsVisible` 为框架计算的有效布尔值。`IsChecked` 支持三态控件的 `null`。`Value` 读取范围控件的有限数字，`Text` 读取支持的文本控件。密码框内容始终屏蔽，超出 8192 字符的文本返回不可判定证据。

`present` 命中一个或多个候选即可成立。`absent` 只有完整枚举所有根且无匹配时成立。已经找到匹配控件即可确认条件未满足。零匹配但存在截断、访问上限、根缺失或扫描异常时保留 Unknown。`equals` 需要唯一匹配及可读的标量值，并按 JSON 标量类型比较。`changed` 在首次唯一匹配时记录真实值和 NodeId，之后只跟踪该 NodeId。节点重建会获得新身份。Agent 不支持属性或被跟踪节点失效时等待以 Unknown 结束，暂时不可读会继续采样。

宿主与 IPC 共用一个绝对截止时间。末次观察为 False 时返回已知未满足。末次观察为 Unknown 或还没有样本时，结果为 Unknown。截止时确认未执行的采样保留上一条观察，可能已经执行但无法取得结果的采样记为 Unknown。截止后到达的样本不参与判定。暂停的目标跳过 IPC，等待恢复并记录不可判定的轮次。取消、目标进程退出、Agent 失联和其他错误各有独立终态。结果保留最后一次按时取得的真实样本、采样时间、耗时及最新不可判定原因。

## 布局

布局字段使用 DIP。`desiredSize` 是框架测量结果。`actualSize` 来自 WPF `RenderSize` 或 Avalonia `Bounds.Size`。`measureValid` 与 `arrangeValid` 是读取当时的有效性标记。挂起布局期间仍可能读取到上次布局通过的数值。`parentBounds` 描述视觉父级的局部矩形。`parentLayoutSlot` 表示上次分配给目标的排列区域，其坐标以父级为基准。布局大小和位置不含最终屏幕绘制、祖先裁剪、变换后可见区域或遮挡判断。根级像素矩形可用 `ui_get what=rect` 查询。

Avalonia 可报告有效的宽高请求、约束、对齐、间距及直接父级 Grid 的行列和跨距。未观察的轨道省略。非 `Layoutable` 节点的测量与排列标记、测量尺寸省略。已观察到的 `false`、零和空集合按原值返回。`widthIsAuto`、`heightIsAuto`、`maxWidthIsUnbounded`、`maxHeightIsUnbounded` 表示已观察到的 Auto 和无上限状态。读取不会强制布局。

WPF 布局还报告可见性和视觉层已有的裁剪、变换标记。宽高、约束、间距、对齐、裁剪开关以及 Grid 行列和跨距，只报告已证实没有修饰的元数据默认值。显式有效值可能包含框架延迟引用，省略这些值。父 Grid 排列有效时，报告已声明行列的实际尺寸，每轴最多 64 项。空数组表示没有显式轨道定义，即便框架仍会使用隐式轨道。排列失效时，已有定义的轨道尺寸省略。

## 属性来源

WPF 使用 `DependencyPropertyHelper.GetValueSource` 的原生类别及表达式、动画、强制值和当前值标记。属性查找从框架基类开始，自定义注册不在扫描范围内。WPF 有效值返回 `Unknown`。可能触发注册回调的只读属性省略优先级。Avalonia 从值存储读取 StyledProperty 的有效值与优先级，已观察到的元数据默认值标记为 `Default`。字符串、字符和敏感值返回 `Redacted`。可能执行应用 Getter 的 DirectProperty 返回 `Unsupported`。优先级不定位到具体 Setter、XAML 文件或资源 Key。绑定源与 DataContext 的语义见[绑定诊断](runtime-binding-diagnostics.md)。

## 样式、模板和主题

样式返回已关联的样式或作用域中的声明，`filter` 对 Setter 属性名精确匹配。模板列出由 `TemplatedParent` 关系证明的既有可视节点，Avalonia 支持按节点名精确匹配。WPF 会跳过可能虚调用应用代码的视觉分支，模板节点名不可用。`hasTemplate` 和 `hasTemplatedParent` 在确定有无时返回布尔值，无法观察时省略。

Avalonia 返回控件的 `ActualThemeVariant`，以及适用时框架提供的请求主题。对应的 `has…Variant` 区分观测到的变体、有证据的空值及未知状态。变体键只有字符串才能报告名称。WPF 返回当前系统高对比度、UxTheme 名称和颜色方案，首次访问可能填充框架的系统缓存。WPF .NET 10 也可返回窗口及应用配置的 `ThemeMode`。系统主题和配置模式不指向控件实际命中的样式或资源。

## 资源声明

对字符串 Key 做精确区分大小写的匹配，可能返回同一 Key 的多处声明。WPF 扫描目标、视觉祖先和应用的资源字典及合并字典。Avalonia 扫描目标、逻辑祖先、顶级窗口和应用的资源字典、合并字典及主题字典。样式、模板和系统字典内的资源不在这两个声明扫描范围。延迟资源值和实际查找胜出项不经此查询求值。读取结构可能初始化框架的空字典或集合。

## 扫描覆盖

资源、样式和模板用 `scan.isComplete` 表示定义范围内是否完成扫描，`scan.gaps` 给出跳过的类型、作用域或限额。`isComplete: true` 加空列表表示该范围内确实没有匹配。`isComplete: false` 加空列表只表示在已查部分未找到匹配。自定义资源 provider、无法访问的 `ResourceInclude`、未公开子样式的 `StyleInclude` 和不安全的模板视觉分支保留各自缺口。`StyleInclude.Children` 为空时加载状态未知。
