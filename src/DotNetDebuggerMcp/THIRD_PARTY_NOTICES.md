# Third-Party Notices

DotNetDebuggerMcp 本体以 MIT 发布（见 NuGet 包 `PackageLicenseExpression`）。下表仅列宿主 NuGet 包实际分发的第三方二进制组件；许可证名称与版权声明按各组件 NuGet 包内 nuspec / LICENSE 文件摘录，版本为本次打包所用版本。

| 组件（随包分发） | 版本 | 许可证 | 版权声明（按包内 nuspec / LICENSE） |
|---|---|---|---|
| ICSharpCode.Decompiler | 11.0.0.9375 | MIT | Copyright 2011-2026 AlphaSierraPapa |
| ClrDebug | 0.4.2 | MIT（包内 `LICENSE` 文件） | Copyright (c) 2022 lordmilko |
| Microsoft.Diagnostics.DbgShim.win-x64（原生 `dbgshim.dll`） | 10.0.731102 | MIT | © Microsoft Corporation. All rights reserved. |
| ModelContextProtocol | 2.4.1 | Apache-2.0 | © Model Context Protocol a Series of LF Projects, LLC. |
| ModelContextProtocol.Core | 2.4.1 | Apache-2.0 | © Model Context Protocol a Series of LF Projects, LLC. |
| McMaster.Extensions.Hosting.CommandLine | 5.1.0 | Apache-2.0 | Copyright © Nate McMaster |
| McMaster.Extensions.CommandLineUtils | 5.1.0 | Apache-2.0 | Copyright © Nate McMaster |
| Microsoft.Windows.SDK.NET.Ref runtimepack（`Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`） | 10.0.22621.57 | Microsoft Software License Terms — Microsoft Windows Software Development Kit (SDK) for Windows 10（包内 `licenseUrl`：https://aka.ms/WinSDKLicenseURL） | © Microsoft Corporation. All rights reserved. |

以下 Microsoft.Extensions.* 与 System.Diagnostics.EventLog 组件均为 MIT，版权声明均为 © Microsoft Corporation. All rights reserved.：

- Microsoft.Extensions.AI.Abstractions（10.11.0）
- Microsoft.Extensions.Caching.Abstractions（10.0.14）
- Microsoft.Extensions.Configuration（10.0.13）、Microsoft.Extensions.Configuration.Abstractions（10.0.14）、Microsoft.Extensions.Configuration.Binder（10.0.13）、Microsoft.Extensions.Configuration.CommandLine（10.0.13）、Microsoft.Extensions.Configuration.EnvironmentVariables（10.0.13）、Microsoft.Extensions.Configuration.FileExtensions（10.0.13）、Microsoft.Extensions.Configuration.Json（10.0.13）、Microsoft.Extensions.Configuration.UserSecrets（10.0.13）
- Microsoft.Extensions.DependencyInjection（10.0.13）、Microsoft.Extensions.DependencyInjection.Abstractions（10.0.14）
- Microsoft.Extensions.Diagnostics（10.0.13）、Microsoft.Extensions.Diagnostics.Abstractions（10.0.14）
- Microsoft.Extensions.FileProviders.Abstractions（10.0.14）、Microsoft.Extensions.FileProviders.Physical（10.0.13）、Microsoft.Extensions.FileSystemGlobbing（10.0.13）
- Microsoft.Extensions.Hosting（10.0.13）、Microsoft.Extensions.Hosting.Abstractions（10.0.14）
- Microsoft.Extensions.Logging（10.0.13）、Microsoft.Extensions.Logging.Abstractions（10.0.14）、Microsoft.Extensions.Logging.Configuration（10.0.13）、Microsoft.Extensions.Logging.Console（10.0.13）、Microsoft.Extensions.Logging.Debug（10.0.13）、Microsoft.Extensions.Logging.EventLog（10.0.13）、Microsoft.Extensions.Logging.EventSource（10.0.13）
- Microsoft.Extensions.Options（10.0.14）、Microsoft.Extensions.Options.ConfigurationExtensions（10.0.13）、Microsoft.Extensions.Primitives（10.0.14）
- System.Diagnostics.EventLog（10.0.13）

说明：`SharpSight.Agent.Avalonia` 对 Avalonia（11.3.0）为 `PrivateAssets` 编译引用，Avalonia 程序集不随宿主包或 Agent 包分发（目标应用自行引用其 Avalonia 版本），故未列为分发组件。WPF Agent 使用的 WPF 框架为系统框架引用，不随包分发。
