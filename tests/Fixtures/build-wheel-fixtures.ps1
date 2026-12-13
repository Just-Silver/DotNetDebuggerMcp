# 构建 ui_wheel_event 真实桌面回归夹具（独立于 AvaloniaSample，避免与其他代理冲突）。
# 产物：<ArtifactsPath>/<AvaloniaVersion>/bin/WheelSample/release/WheelSample.exe
# 用法：powershell -ExecutionPolicy Bypass -File tests/Fixtures/build-wheel-fixtures.ps1
param(
    [string]$ArtifactsPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'TestData/WheelSample'),
    [string[]]$Versions = @('11.3.0', '12.0.0', '12.2.1')
)

$ErrorActionPreference = 'Stop'
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)
$project = Join-Path $PSScriptRoot 'WheelSample/WheelSample.csproj'

foreach ($version in $Versions) {
    $out = Join-Path $ArtifactsPath $version
    Write-Host "dotnet build $project -c Release --artifacts-path $out -p:AvaloniaVersion=$version"
    dotnet build $project -c Release --artifacts-path $out -p:AvaloniaVersion=$version
    if ($LASTEXITCODE) { throw "WheelSample ($version) 构建失败（exit=$LASTEXITCODE）" }
}

Get-ChildItem $ArtifactsPath -Recurse -Filter WheelSample.exe | ForEach-Object { Write-Host "生成: $($_.FullName)" }
