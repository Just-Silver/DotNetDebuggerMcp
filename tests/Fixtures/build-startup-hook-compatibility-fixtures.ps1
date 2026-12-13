param(
    [Parameter(Mandatory = $true)]
    [string]$ArtifactsPath,
    [string]$Configuration = 'Release'
)

# SH-F03 兼容验收夹具的可复现生成入口（source ZIP 重现用）。
# 兼容夹具与宿主测试必须使用同一个绝对 ArtifactsPath：两边复制的 SharpSight.Agent.* 是同一份编译字节，
# 等价于「应用引用同版本 NuGet、宿主内置同一版本包」；分开构建会因 MVID 不同误判 Core 冲突。
# 冲突夹具故意使用独立子路径 + 非确定性构建，只用于验证不同 MVID 的 Core-only 会被明确拒绝。
$ErrorActionPreference = 'Stop'
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

function Invoke-DotNet([string]$Command, [string]$Project, [string]$Artifacts, [string[]]$Options = @()) {
    Write-Host "dotnet $Command $Project -c $Configuration --artifacts-path $Artifacts $Options"
    dotnet $Command $Project -c $Configuration --artifacts-path $Artifacts @Options
    if ($LASTEXITCODE) { throw "构建失败（exit=$LASTEXITCODE）：$Project" }
}

$compatible = 'StartupHookReferencedWpf', 'StartupHookReferencedAvalonia', 'StartupHookCoreOnlyWpf', 'StartupHookCoreOnlyAvalonia'
foreach ($name in $compatible) {
    Invoke-DotNet build (Join-Path $PSScriptRoot "$name/$name.csproj") $ArtifactsPath
}

# 单文件目标：清单内包含当前框架 Agent；测试读取 bundle 内嵌 deps 并实际复用。
Invoke-DotNet publish (Join-Path $PSScriptRoot 'StartupHookReferencedWpf/StartupHookReferencedWpf.csproj') $ArtifactsPath `
    @('-r', 'win-x64', '--self-contained', '-p:PublishSingleFile=true', '-p:IncludeAllContentForSelfExtract=true')

# 冲突夹具：独立 artifacts 子路径 + 非确定性构建，生成与宿主载荷不同 MVID 的当前 API Core。
Invoke-DotNet build (Join-Path $PSScriptRoot 'StartupHookCoreOnlyMismatchWpf/StartupHookCoreOnlyMismatchWpf.csproj') `
    (Join-Path $ArtifactsPath 'mismatch') @('-p:Deterministic=false')

# 宿主测试与兼容夹具共用同一个绝对路径，确保 Core/Wpf/Avalonia 字节同源。
Invoke-DotNet build (Join-Path $repo 'tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj') $ArtifactsPath

Write-Host "SH-F03 兼容夹具与宿主测试已生成：$ArtifactsPath"
