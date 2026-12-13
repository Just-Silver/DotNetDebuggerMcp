# 构建 R2-F08 专用的同源显式 Agent 夹具（不依赖 Startup Hook，不修改主生成脚本）。
# 用法：powershell -ExecutionPolicy Bypass -File tests/Fixtures/build-clr-queue-fixtures.ps1
param(
    [string]$OutDir = (Join-Path (Split-Path $PSScriptRoot -Parent) "TestData")
)
$ErrorActionPreference = 'Stop'
$OutDir = [IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function Build-Fixture([string]$Project, [string]$Name) {
    Write-Host ">>> dotnet build $Project -c Release"
    dotnet build $Project -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "构建失败：$Project（exit=$LASTEXITCODE）" }

    $source = Join-Path $PSScriptRoot "$Name\bin\Release\net10.0-windows"
    if (-not (Test-Path $source)) { throw "未找到构建输出：$source" }
    $destination = Join-Path $OutDir $Name
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    Copy-Item (Join-Path $source '*') $destination -Recurse -Force
    Write-Host "已生成 $destination"
}

Build-Fixture (Join-Path $PSScriptRoot "ClrQueueWpf\ClrQueueWpf.csproj") "ClrQueueWpf"
Build-Fixture (Join-Path $PSScriptRoot "ClrQueueAvalonia\ClrQueueAvalonia.csproj") "ClrQueueAvalonia"

Write-Host ""
Write-Host "R2-F08 夹具已生成。定向运行："
Write-Host "dotnet test --project tests/DotNetDebuggerMcp.Tests/DotNetDebuggerMcp.Tests.csproj -c Release -- --filter-class DotNetDebuggerMcp.Tests.R2F08ClrQueueTests"
