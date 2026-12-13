<!-- 职责：本地参考源码的权威清单（路径、身份、版本证据、许可证、用途、缺失状态、入口）；不写：研究成果、功能结论、实现方案。 -->

# 参考源码清单

2026-12-09 从仓库根目录相对路径 `../ReferenceSources/` 只读盘点。原始记录随本阶段审查包分发。

- **原始可复核日志**：`.review/work/phase-roadmap-rebaseline/reference-inventory.log`
- **审查版（含阶段映射与缺口表）**：`.review/phase-roadmap-rebaseline/REFERENCE_SOURCE_INVENTORY.md`
- 快照时间：全部项目目录 LastWriteTime 为 2026-12-09 22:16–22:19；总计约 1.28 GB、20 个项目。

## 证据边界

1. **20/20 项目均无 `.git`**：commit / branch / tag 不可核。下表"版本证据"一律为**快照内文件内容**（package.json、Directory.Build.props、CHANGELOG 等），不是上游发布 tag。
2. **项目身份**以 `package.json` 的 `repository`、README 内仓库链接、LICENSE 版权行为准，**不以目录名为准**。
3. 未联网核验上游最新状态；"⚠"表示版本在快照中未固化或存在占位/不一致。
4. 更新本清单时：重新盘点须同步更新日志与审查版，并在此注明新日期与新日志路径。

## 项目清单

| 实际路径 | 项目身份（证据） | 版本证据 ⚠=不可核 | 许可证（根 LICENSE） | 对本仓库的用途 |
|---|---|---|---|---|
| `Agent/opencode` | opencode（repository → `github.com/anomalyco/opencode`） | `2.4.6` | MIT | 阶段 08：agent 宿主/CLI/协议参考；MCP 实现在 `packages/core/src/mcp`，SDK 为 `packages/sdk`、`packages/protocol` |
| `CodeGraph/codegraph` | CodeGraph（`github.com/colbymchenry/codegraph`） | `1.6.7` | MIT | 阶段 08：代码图谱 MCP 工具面参考 |
| `Debugger/diagnostics` | dotnet/diagnostics | `VersionPrefix 11.0.0` | MIT | SOS/运行时诊断工具历史参考 |
| `Debugger/dnSpy` | **dnSpyEx**（dnSpy 非官方延续） | `6.6.0.0` / `v6.6.0` | **GPL-3.0** | .NET 反编译/调试 UI 参考；**GPL 仅阅读参考，禁止复制代码**（阶段 09 重点） |
| `Debugger/ILSpy` | icsharpcode/ILSpy | ⚠ `8.0.0.0-noversion` | MIT | 本仓库直接依赖 `ICSharpCode.Decompiler` 的源码与测试入口 |
| `Debugger/netcoredbg` | Samsung/netcoredbg | `src/version.h`：`3.2.0-1`（生成文件；上游提交不可核） | MIT | GDB/MI + DAP 调试器实现参考 |
| `MCP/chrome-devtools-mcp` | ChromeDevTools/chrome-devtools-mcp | `1.15.0` | Apache-2.0 | 阶段 03/08：浏览器 DevTools MCP 参考 |
| `MCP/context7` | upstash/context7 | 根 `1.0.0`（monorepo 根）；发布包 `@upstash/context7-mcp 4.9.8` 等 | MIT | 阶段 08：文档检索 MCP 参考 |
| `MCP/csharp-sdk` | modelcontextprotocol/csharp-sdk | `VersionPrefix 2.3.0` | MIT→Apache-2.0 过渡 | MCP C# SDK 参考（宿主实现对照） |
| `MCP/github-mcp-server` | github/github-mcp-server | ⚠ `server.json` `${VERSION}` 占位 | MIT | 阶段 08：大型 MCP server 工程结构参考 |
| `MCP/microsoft-mcp` | **microsoft/mcp**（README 链接；`azmcp.dll` Azure MCP Server） | ⚠ 无 `<Version>`，仅 `net10.0` | MIT（含 NOTICE.txt） | 阶段 08：多 server 仓库组织方式参考 |
| `MCP/playwright-mcp` | microsoft/playwright-mcp | `0.0.86` | Apache-2.0 | 阶段 00.7/03/08：浏览器自动化 MCP 参考 |
| `Protocol/inspector` | modelcontextprotocol/inspector | `2.18.0` | MIT→Apache-2.0 过渡 | MCP 协议调试/检查工具参考 |
| `Protocol/modelcontextprotocol` | MCP 规范仓库 | `specification 0.1.0`；schema 最新 `2026-07-28` | MIT→Apache-2.0 过渡 | **MCP 协议单一事实源**（`schema/2026-07-28/`） |
| `Protocol/typescript-sdk` | modelcontextprotocol/typescript-sdk | `2.0.0-alpha.0`（v2，实现 2026-07-28 spec） | Apache-2.0（package.json）/ LICENSE 为过渡声明 | MCP TS SDK 实现参考 |
| `UI/Avalonia` | AvaloniaUI/Avalonia | ⚠ `12.3.999`（开发占位） | MIT（含 NOTICE.md） | 阶段 00.7/03：Avalonia 框架行为参考 |
| `UI/playwright` | microsoft/playwright（`playwright-internal`） | `1.66.0-next` | Apache-2.0（含 NOTICE） | 阶段 00.7/08：浏览器自动化框架参考 |
| `UI/snoopwpf` | snoopwpf/snoop（维护者 Bastian Schmidt） | Changelog `6.2.0` | **Ms-PL** | 阶段 03：WPF 检查器（视觉/逻辑树、属性修改）参考 |
| `UI/Spyglass` | Spyglass（NuGet `TKCode.Spyglass.*`） | ⚠ 不一致：props `0.1.0-dev` vs CHANGELOG `0.2.3` | MIT | 阶段 00.7/03/04：进程外调试 + 进程内 Agent + MCP server 参考 |
| `UI/wpf` | dotnet/wpf | ⚠ 无发布版本；`TargetFrameworkVersion 12.0` | MIT | WPF 框架行为（绑定/属性/事件）参考 |

按项目互斥统计，MIT 11 项、Apache-2.0 3 项、含 MIT/Apache-2.0 过渡声明 4 项、GPL-3.0 与 Ms-PL 各 1 项。复用许可证按实际文件核对。

## 缺失状态（实测，更新清单时复核）

| ID | 状态 |
|---|---|
| G1 | 全部 20 项无 `.git`，commit 级证据不可得。需要精确版本时另行取得上游提交证据。 |
| G2 | `UI/Spyglass` 无 WPF 应用检查能力的本地证据（仅 Avalonia；WPF 命中全在 VS 扩展宿主自身依赖）——"Spyglass WPF" 待上游核验 |
| G3 | 10 个子模块目录为空壳：dnSpy 7 个（含 `Extensions/ILSpy.Decompiler/ICSharpCode.Decompiler`、Roslyn.ExpressionCompiler、Mono.Debugger.Soft、NRefactory、ICSharpCode.TreeView、dnSpy.Images、netcorefiles）、ILSpy `ILSpy-tests`、Avalonia `external/XamlX`、`external/Avalonia.DBus` |
| G4 | `ReferenceSources` 根目录无来源清单（无 manifest），上游 URL 只能逐项目反推 |
| G5 | 版本不可核/占位 5 组：github-mcp-server、ILSpy、Avalonia、csharp-sdk/microsoft-mcp/wpf、Spyglass（props 与 CHANGELOG 不一致）。netcoredbg 快照 `src/version.h` 固化 `3.2.0-1`，但项目没有 Git 元数据。 |
| G6 | `UI/Spyglass/design/` 不存在（README 引用 `design/README.md`） |
| G7 | `MCP/playwright-mcp` 仅 44 文件属上游精简（src/tests/utils 齐全），非缺失 |

## 代表性源码/测试入口（仅登记，研究将来开展）

阶段研究可从这些已定位的方法切入：WPF `DependencyPropertyHelper.GetValueSource`、Avalonia `AvaloniaObjectExtensions.GetDiagnostic`、Spyglass `ActionHandlers.WaitAsync` 和 `Check`、OpenCode `packages/core/src/mcp/instructions.ts`，以及 MCP C# SDK `McpClientToolTests` 的输出 schema 和 `StructuredContent` 用例。方法级抽查只证明快照中的机制和测试入口。具体支持版本协议、IPC 长请求和实际模型上下文仍须按阶段验证。

| 参考 | 源码入口 | 测试入口 |
|---|---|---|
| UI/snoopwpf | `Snoop.Core/`、`Snoop.GenericInjector/`、`Snoop.InjectorLauncher/` | `Snoop.Core.Tests/`、`TestHarnesses/` |
| UI/Avalonia | `src/` | `tests/` |
| UI/Spyglass | `src/Spyglass.App`、`src/Spyglass.Agent(.Advanced)`、`src/Spyglass.Mcp`、`src/Spyglass.Protocol`、`src/Spyglass.StartupHook` | `tests/Spyglass.Protocol.Tests`、`tests/Spyglass.StartupHook.Tests`、`tests/Spyglass.IntegrationTests` |
| UI/playwright | `packages/` | `tests/` |
| MCP/chrome-devtools-mcp | `src/`、`docs/` | `tests/`、`tests/e2e/` |
| MCP/playwright-mcp | `src/`、`cli.js`、`index.js` | `tests/`、`playwright.config.ts` |
| MCP/github-mcp-server | `cmd/`、`internal/`、`pkg/`、`docs/` | `e2e/`、`internal/**/*_test.go` |
| MCP/microsoft-mcp | `servers/`、`core/Microsoft.Mcp.Core`、`core/Azure.Mcp.Core` | `core/*/tests/`（6 个测试工程） |
| MCP/context7 | `packages/mcp/`、`packages/sdk/`、`packages/cli/` | `packages/mcp/test/`、`packages/cli/src/__tests__/` |
| Agent/opencode | `packages/core/src/mcp/`、`packages/sdk/`、`packages/protocol/`、`packages/server/` | `packages/core/test/mcp/`、`packages/cli/test/` |
| Protocol/typescript-sdk | `packages/` | `test/`、`packages/*/test/` |
| Protocol/modelcontextprotocol | `schema/2026-07-28/`、`docs/`、`seps/` | `tools/sep-automation/test/` |
| Protocol/inspector | `core/mcp/`、`clients/{web,cli,tui,mcpdo}/`、`specification/` | `core/mcp/__tests__/`、`clients/*/__tests__/` |
| MCP/csharp-sdk | `src/` | `tests/ModelContextProtocol.Tests` 等 3 套 |
| Debugger/ILSpy | `ICSharpCode.Decompiler/` | `ICSharpCode.Decompiler.Tests/`、`ICSharpCode.ILSpyCmd.Tests/` |
| Debugger/dnSpy | `dnSpy/`、`Extensions/`、`Libraries/` | `Extensions/dnSpy.Debugger/dnSpy.Debugger.DotNet.Interpreter/Tests/` |
| Debugger/diagnostics | `src/` | `src/tests/`、`src/tests/SOS.Tests/` |
| Debugger/netcoredbg | `src/`、`docs/` | `test-suite/` |
| UI/wpf | `src/Microsoft.DotNet.Wpf/` | `src/Microsoft.DotNet.Wpf/tests/` |
