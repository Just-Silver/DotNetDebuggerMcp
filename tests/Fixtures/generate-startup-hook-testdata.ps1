param([Parameter(Mandatory)][string]$ArtifactsPath)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)

# Phase 03 视觉诊断矩阵收据：五个 Startup Hook 版本格的来源证据。
# 结构与 build-binding-diagnostic-fixtures.ps1 一致（测试侧以显式根清单校验）；
# 同时纳入各 Agent 源码根，避免应用夹具不变但适配器源码漂移时沿用旧回执。
$SourceRoots = @(
    'tests/Fixtures/WpfBindingSample'
    'tests/Fixtures/AvaloniaSample'
    'tests/Fixtures/StartupHookWpf'
    'tests/Fixtures/StartupHookAvalonia'
    'tests/Fixtures/VisualProbes'
    'src/SharpSight.Agent.Core'
    'src/SharpSight.Agent.StartupHook'
    'src/SharpSight.Agent.Wpf'
    'src/SharpSight.Agent.Avalonia'
)
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$ReceiptPath = Join-Path $ArtifactsPath 'fixture-provenance.json'
# 收据先删后写：构建中途失败不会留下看似有效的旧收据。
if (Test-Path -LiteralPath $ReceiptPath) { Remove-Item -LiteralPath $ReceiptPath }

function Get-FileSha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-SourceFingerprint {
    $paths = [Collections.Generic.List[string]]::new()
    foreach ($root in $SourceRoots) {
        $dir = Join-Path $RepoRoot ($root -replace '/', [IO.Path]::DirectorySeparatorChar)
        if (-not (Test-Path -LiteralPath $dir)) { throw "夹具来源目录不存在：$dir" }
        foreach ($file in Get-ChildItem -LiteralPath $dir -Recurse -File -Force) {
            $relative = $file.FullName.Substring($RepoRoot.Length + 1) -replace '\\', '/'
            $segments = $relative -split '/'
            if (@($segments | Where-Object { $_ -ieq 'bin' -or $_ -ieq 'obj' }).Count -gt 0) { continue }
            $paths.Add($relative)
        }
    }
    # 与测试侧相同：按序拼 "路径\nsha256\n" 再整体取哈希，顺序与换行必须逐字一致。
    $paths.Sort([StringComparer]::Ordinal)
    $builder = [Text.StringBuilder]::new()
    foreach ($relative in $paths) {
        $full = Join-Path $RepoRoot ($relative -replace '/', [IO.Path]::DirectorySeparatorChar)
        [void]$builder.Append($relative).Append("`n").Append((Get-FileSha256 $full)).Append("`n")
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($builder.ToString())
    ([BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($bytes)) -replace '-', '').ToLowerInvariant()
}

$FingerprintBefore = Get-SourceFingerprint

function Invoke-FixtureBuild([string]$Command, [string]$Project, [string]$Name, [string[]]$Options) {
    $projectPath = Join-Path $PSScriptRoot "$Project/$Project.csproj"
    $output = Join-Path $ArtifactsPath $Name
    Write-Host "dotnet $Command $projectPath -c Release --artifacts-path $output $Options"
    dotnet $Command $projectPath -c Release --artifacts-path $output @Options
    if ($LASTEXITCODE) { throw "夹具 $Name 构建失败（exit=$LASTEXITCODE）" }
}

Invoke-FixtureBuild build StartupHookWpf wpf8 @('-p:FixtureFramework=net8.0-windows')
Invoke-FixtureBuild build StartupHookWpf wpf10 @('-p:FixtureFramework=net10.0-windows')
Invoke-FixtureBuild build StartupHookAvalonia ava1130 @('-p:AvaloniaVersion=11.3.0')
Invoke-FixtureBuild build StartupHookAvalonia ava1127 @('-p:AvaloniaVersion=11.2.7')
Invoke-FixtureBuild build StartupHookAvalonia ava1200 @('-p:AvaloniaVersion=12.0.0')
Invoke-FixtureBuild build StartupHookAvalonia ava1221 @('-p:AvaloniaVersion=12.2.1')

# 五版本矩阵格建成后立即盖章：后续 console/兼容/发布变体失败不阻断矩阵验收，
# 但构建期间源码漂移仍按前后指纹不一致拒绝写入。
$FingerprintAfter = Get-SourceFingerprint
if ($FingerprintAfter -ne $FingerprintBefore) {
    throw "构建期间源码发生变更（前 $FingerprintBefore ≠ 后 $FingerprintAfter）：产物可能混合来源，拒绝写入收据。"
}
$artifacts = [ordered]@{}
foreach ($cell in @(
        @{ key = 'wpf8'; dir = 'bin/StartupHookWpf/release'; app = 'WpfBindingSample' },
        @{ key = 'wpf10'; dir = 'bin/StartupHookWpf/release'; app = 'WpfBindingSample' },
        @{ key = 'ava1130'; dir = 'bin/StartupHookAvalonia/release'; app = 'AvaloniaSample' },
        @{ key = 'ava1200'; dir = 'bin/StartupHookAvalonia/release'; app = 'AvaloniaSample' },
        @{ key = 'ava1221'; dir = 'bin/StartupHookAvalonia/release'; app = 'AvaloniaSample' })) {
    $exeRelative = "$($cell.key)/$($cell.dir)/$($cell.app).exe"
    $exeFull = Join-Path $ArtifactsPath ($exeRelative -replace '/', [IO.Path]::DirectorySeparatorChar)
    if (-not (Test-Path -LiteralPath $exeFull)) { throw "矩阵格产物缺失：$exeFull" }
    $exeDir = Split-Path $exeFull -Parent
    $files = [ordered]@{}
    foreach ($file in Get-ChildItem -LiteralPath $exeDir -File) {
        $relative = $file.FullName.Substring($ArtifactsPath.Length + 1) -replace '\\', '/'
        $files[$relative] = Get-FileSha256 $file.FullName
    }
    $artifacts[$cell.key] = [ordered]@{ exe = $exeRelative; files = $files }
}
$receipt = [ordered]@{
    schema            = 1
    accessPath        = 'startup-hook'
    builtAtUtc        = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    sourceFingerprint = $FingerprintAfter
    artifacts         = $artifacts
}
$tempPath = $ReceiptPath + '.tmp'
[System.IO.File]::WriteAllText($tempPath, ($receipt | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
Move-Item -LiteralPath $tempPath -Destination $ReceiptPath -Force
Write-Host "来源收据: $ReceiptPath"

Invoke-FixtureBuild build StartupHookConsole console @()
Invoke-FixtureBuild build ThirdPartyStartupHook third-party @()
Invoke-FixtureBuild publish StartupHookWpf self-contained @('-r', 'win-x64', '--self-contained')
Invoke-FixtureBuild publish StartupHookWpf single-file @('-r', 'win-x64', '--self-contained', '-p:PublishSingleFile=true', '-p:IncludeAllContentForSelfExtract=true')
Invoke-FixtureBuild publish AvaloniaSample explicit-single-file @('-r', 'win-x64', '--self-contained', '-p:PublishSingleFile=true')
