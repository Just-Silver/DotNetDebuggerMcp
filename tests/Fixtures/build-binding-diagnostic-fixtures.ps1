param(
    [string]$ArtifactsPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'TestData/BindingDiagnostics')
)

$ErrorActionPreference = 'Stop'
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)

$ReceiptFileName = 'fixture-provenance.json'
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
# 收据指纹覆盖的来源：夹具直接源码 + 产物内嵌的 Agent 库源码（tests/Shared/BindingFixtureProvenance.cs 须逐字一致）。
$SourceRoots = @(
    'tests/Fixtures/WpfBindingDiagnosticSample'
    'tests/Fixtures/AvaloniaBindingSample'
    'tests/Fixtures/VisualProbes'
    'src/SharpSight.Agent.Core'
    'src/SharpSight.Agent.Wpf'
    'src/SharpSight.Agent.Avalonia'
)

# 收据先删后写：构建中途失败不会留下看似有效的旧收据，测试入口即按缺证拒绝。
$ReceiptPath = Join-Path $ArtifactsPath $ReceiptFileName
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
    # 必须原地排序：[Array]::Sort 对 List<T> 只排副本，枚举顺序会与测试侧的序数排序分叉。
    $paths.Sort([StringComparer]::Ordinal)
    $builder = [Text.StringBuilder]::new()
    foreach ($relative in $paths) {
        $full = Join-Path $RepoRoot ($relative -replace '/', [IO.Path]::DirectorySeparatorChar)
        [void]$builder.Append($relative).Append("`n").Append((Get-FileSha256 $full)).Append("`n")
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($builder.ToString())
    ([BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($bytes)) -replace '-', '').ToLowerInvariant()
}

function Build-Fixture([string]$Project, [string]$Output, [string[]]$Options) {
    Write-Host "dotnet build $Project -c Release --artifacts-path $Output $Options"
    # 输出走 host 而非 success 流：调用方以 $exe = Build-Fixture ... 接返回值，避免 dotnet 输出混入。
    dotnet build $Project -c Release --artifacts-path $Output @Options | Out-Host
    if ($LASTEXITCODE) { throw "夹具构建失败（exit=$LASTEXITCODE）：$Project" }
    $executables = @(Get-ChildItem -LiteralPath (Join-Path $Output 'bin') -Recurse -File -Filter ([IO.Path]::GetFileNameWithoutExtension($Project) + '.exe'))
    if ($executables.Count -ne 1) { throw "夹具输出缺失或有歧义：$Output" }
    Write-Host "生成: $($executables[0].FullName)"
    return $executables[0].FullName
}

# 收据条目：exe 同级文件逐个记哈希（exe/dll/runtimeconfig 等测试实际加载的产物）；
# runtimes/ 等子树是 NuGet 原生载荷、非夹具产物，不参与来源判定。
function New-ArtifactEntry([string]$ExePath) {
    $exeDir = Split-Path $ExePath -Parent
    $files = [ordered]@{}
    foreach ($file in Get-ChildItem -LiteralPath $exeDir -File) {
        $relative = $file.FullName.Substring($ArtifactsPath.Length + 1) -replace '\\', '/'
        $files[$relative] = Get-FileSha256 $file.FullName
    }
    $exeRelative = $ExePath.Substring($ArtifactsPath.Length + 1) -replace '\\', '/'
    if (-not $files.Contains($exeRelative)) { throw "夹具 exe 不在产物清单中：$exeRelative" }
    return [ordered]@{ exe = $exeRelative; files = $files }
}

# 构建前指纹：构建期间并行编辑源码会让五格产物来自混合来源，收据不得给混合产物盖章。
$FingerprintBefore = Get-SourceFingerprint

$wpf = Join-Path $PSScriptRoot 'WpfBindingDiagnosticSample/WpfBindingDiagnosticSample.csproj'
$artifacts = [ordered]@{}
foreach ($framework in 'net8.0-windows', 'net10.0-windows') {
    $exe = Build-Fixture $wpf (Join-Path $ArtifactsPath "wpf/$framework") @('-f', $framework)
    $artifacts["wpf/$framework"] = New-ArtifactEntry $exe
}

$avalonia = Join-Path $PSScriptRoot 'AvaloniaBindingSample/AvaloniaBindingSample.csproj'
foreach ($version in '11.3.0', '12.0.0', '12.2.1') {
    $exe = Build-Fixture $avalonia (Join-Path $ArtifactsPath "avalonia/$version") @("-p:AvaloniaVersion=$version")
    $artifacts["avalonia/$version"] = New-ArtifactEntry $exe
}

# 构建后复算：与构建前不等说明构建期间源码被改（产物混合来源），拒绝盖章并保持无收据状态。
$FingerprintAfter = Get-SourceFingerprint
if ($FingerprintAfter -ne $FingerprintBefore) {
    throw "构建期间源码发生变更（前 $FingerprintBefore ≠ 后 $FingerprintAfter）：五格产物可能混合来源，拒绝写入收据。请待源码稳定后重新构建。"
}

$receipt = [ordered]@{
    schema            = 1
    builtAtUtc        = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    sourceFingerprint = $FingerprintAfter
    artifacts         = $artifacts
}
$tempPath = $ReceiptPath + '.tmp'
[System.IO.File]::WriteAllText($tempPath, ($receipt | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
Move-Item -LiteralPath $tempPath -Destination $ReceiptPath -Force
Write-Host "来源收据: $ReceiptPath"
