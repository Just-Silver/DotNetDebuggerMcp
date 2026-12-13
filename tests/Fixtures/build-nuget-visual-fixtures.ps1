# 构建 phase03 视觉诊断的「实际 NuGet 接入」五版本夹具矩阵：
# 1) 用当前源码 pack 三个 SharpSight.Agent.* 包到本地 feed；
# 2) 从 tests/Fixtures 当前源码生成消费方（csproj 改 PackageReference，NuGet.Config 局部 feed + 全局缓存做离线源）；
# 3) 隔离 NUGET_PACKAGES 下构建 WPF net8/net10 与 Avalonia 11.3.0/12.0.0/12.2.1 五格；
# 4) 五格全部成功且构建前后源码指纹一致才写 <ArtifactsPath>/fixture-provenance.json（先删后写，缺证即拒绝）。
#    收据结构与 build-binding-diagnostic-fixtures.ps1 一致（测试侧 BindingFixtureProvenance 直接复用），
#    另附 packages 字段记录三个 nupkg 的路径与 sha256，供测试把已加载 DLL 字节与包内容比对。
# 用法：pwsh -File tests/Fixtures/build-nuget-visual-fixtures.ps1 -ArtifactsPath <产物根> [-WorkPath <构建工作区>]
param(
    [Parameter(Mandatory = $true)]
    [string]$ArtifactsPath,

    [string]$WorkPath,

    [string[]]$AvaloniaVersions = @('11.3.0', '12.0.0', '12.2.1')
)

$ErrorActionPreference = 'Stop'
# 退出码一律显式判定；交给原生命令自动错误化会吞掉自定义失败信息。
$PSNativeCommandUseErrorActionPreference = $false

$ArtifactsPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ArtifactsPath))
if (-not $AvaloniaVersions -or @($AvaloniaVersions | Select-Object -Unique).Count -ne $AvaloniaVersions.Count) {
    throw '-AvaloniaVersions 不能为空且不得重复。'
}
foreach ($version in $AvaloniaVersions) {
    $parsedVersion = $null
    if (-not [version]::TryParse($version, [ref]$parsedVersion)) { throw "非法 Avalonia 版本号：$version" }
}
if (-not $WorkPath) { $WorkPath = Join-Path $ArtifactsPath '.build' }
$WorkPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($WorkPath))

New-Item -ItemType Directory -Path $ArtifactsPath -Force | Out-Null
New-Item -ItemType Directory -Path $WorkPath -Force | Out-Null

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$LogPath = Join-Path $ArtifactsPath "phase03-nuget-matrix-$stamp.log"
$suffix = 0
while (Test-Path -LiteralPath $LogPath) {
    $suffix++
    $LogPath = Join-Path $ArtifactsPath "phase03-nuget-matrix-$stamp-$suffix.log"
}
[IO.File]::WriteAllText($LogPath, '')

function Write-Log([string]$Message) {
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Write-Host $line
    Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
}

function Invoke-Checked([string]$Label, [string]$Command, [string[]]$Arguments) {
    Write-Log "[$Label] $Command $($Arguments -join ' ')"
    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $global:LASTEXITCODE = $null
    try {
        $lines = @(& $Command @Arguments 2>&1)
        $exit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousEap
    }
    foreach ($line in $lines) { Write-Log "  $line" }
    if ($null -eq $exit -or $exit -ne 0) { throw "步骤失败（exit=$exit）：$Label" }
}

$RepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
# 指纹根清单与算法必须与 tests/Shared/BindingFixtureProvenance.cs 逐字一致，否则测试侧无法核验收据。
$SourceRoots = @(
    'tests/Fixtures/WpfBindingDiagnosticSample'
    'tests/Fixtures/AvaloniaBindingSample'
    'tests/Fixtures/VisualProbes'
    'src/SharpSight.Agent.Core'
    'src/SharpSight.Agent.Wpf'
    'src/SharpSight.Agent.Avalonia'
)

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

# 收据条目：exe 同级文件逐个记哈希（exe/dll/runtimeconfig/deps 等测试实际加载的产物）。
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

# deps.json/runtimeconfig 探测：框架与包版本是「实际 NuGet 消费」的构建期证据。
function Get-Probe([string]$ExePath) {
    $dir = Split-Path $ExePath -Parent
    $base = [IO.Path]::GetFileNameWithoutExtension($ExePath)
    $runtimeConfigPath = Join-Path $dir "$base.runtimeconfig.json"
    $depsPath = Join-Path $dir "$base.deps.json"
    if (-not (Test-Path -LiteralPath $runtimeConfigPath)) { throw "缺少 runtimeconfig：$runtimeConfigPath" }
    if (-not (Test-Path -LiteralPath $depsPath)) { throw "缺少 deps.json：$depsPath" }

    $runtimeConfig = Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json
    $tfm = $runtimeConfig.runtimeOptions.tfm
    $deps = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
    if ($null -eq $deps.libraries) { throw "deps.json 缺少 libraries：$depsPath" }
    $packages = [ordered]@{}
    foreach ($property in $deps.libraries.PSObject.Properties) {
        if ($property.Value.type -ne 'package') { continue }
        $separator = $property.Name.LastIndexOf('/')
        if ($separator -lt 1) { throw "deps.json 包条目格式异常：$($property.Name)" }
        $packages[$property.Name.Substring(0, $separator)] = $property.Name.Substring($separator + 1)
    }
    return [ordered]@{ tfm = $tfm; packages = $packages }
}

function Assert-Probe($Entry, [string]$Key) {
    $probe = $Entry['probe']
    $packages = $probe['packages']
    $agentPackages = if ($Key.StartsWith('wpf/')) {
        'SharpSight.Agent.Core', 'SharpSight.Agent.Wpf'
    } else {
        'SharpSight.Agent.Core', 'SharpSight.Agent.Avalonia'
    }
    foreach ($id in $agentPackages) {
        if (-not $packages.Contains($id)) { throw "$Key 的 deps.json 缺少包条目 $id：不是实际 NuGet 消费。" }
        if ($packages[$id] -ne $packageVersions[$id]) { throw "$Key 的 $id 版本 $($packages[$id]) 与本地 feed $($packageVersions[$id]) 不符。" }
    }
    if ($Key.StartsWith('wpf/')) {
        if ($packages.Contains('Avalonia')) { throw "$Key 的 WPF 产物不应包含 Avalonia 包。" }
        $major = [int][regex]::Match($Key, '^wpf/net(\d+)').Groups[1].Value
        if ($probe.tfm -ne "net$major.0") { throw "$Key 的 tfm $($probe.tfm) 与变体键不符。" }
    } else {
        $version = $Key.Substring('avalonia/'.Length)
        if (-not $packages.Contains('Avalonia') -or $packages['Avalonia'] -ne $version) {
            throw "$Key 的 Avalonia=$($packages['Avalonia']) 与变体版本 $version 不符。"
        }
        if ([version]$version -ge [version]'12.0.0' -and -not $packages.Contains('Avalonia.HarfBuzz')) {
            throw "Avalonia $version 应包含 Avalonia.HarfBuzz：$Key"
        }
    }
}

$ReceiptPath = Join-Path $ArtifactsPath 'fixture-provenance.json'
# 收据先删后写：构建中途失败不会留下看似有效的旧收据。
if (Test-Path -LiteralPath $ReceiptPath) { Remove-Item -LiteralPath $ReceiptPath }

Write-Log "产物根: $ArtifactsPath"
Write-Log "工作区: $WorkPath"
Write-Log "日志: $LogPath"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '未找到 dotnet CLI。' }

try {
    $FingerprintBefore = Get-SourceFingerprint
    Write-Log "来源指纹（构建前）：$FingerprintBefore"

    # 1) 当前源码打包到本地 feed。
    $packages = Join-Path $WorkPath 'packages'
    New-Item -ItemType Directory -Path $packages -Force | Out-Null
    foreach ($project in 'SharpSight.Agent.Core', 'SharpSight.Agent.Wpf', 'SharpSight.Agent.Avalonia') {
        Invoke-Checked "pack-$project" dotnet @('pack', (Join-Path $RepoRoot "src/$project/$project.csproj"),
            '-c', 'Release', '-o', $packages, '-m:1')
    }

    # 包版本以实际产出的 nupkg 为准，避免硬编码版本与 csproj 漂移。
    $packageVersions = @{}
    foreach ($id in 'SharpSight.Agent.Core', 'SharpSight.Agent.Wpf', 'SharpSight.Agent.Avalonia') {
        $found = @(Get-ChildItem -LiteralPath $packages -File -Filter "$id.*.nupkg")
        if ($found.Count -ne 1) { throw "本地 feed 中 $id.*.nupkg 不唯一或缺失（找到 $($found.Count) 个）。" }
        $name = $found[0].Name
        if (-not $name.StartsWith("$id.", [StringComparison]::Ordinal)) { throw "nupkg 命名异常：$name" }
        $packageVersions[$id] = $name.Substring($id.Length + 1).Replace('.nupkg', '')
        $packageVersions["$id.nupkg"] = $found[0].FullName
    }
    foreach ($id in 'SharpSight.Agent.Core', 'SharpSight.Agent.Wpf', 'SharpSight.Agent.Avalonia') {
        Write-Log "包: $id $($packageVersions[$id])"
    }

    # 2) 消费方：拷当前夹具源码（排除 bin/obj），csproj 改 PackageReference，NuGet.Config 指局部 feed。
    $consumers = Join-Path $WorkPath 'package-consumers'
    if (Test-Path -LiteralPath $consumers) { Remove-Item -LiteralPath $consumers -Recurse -Force }
    New-Item -ItemType Directory -Path $consumers -Force | Out-Null

    foreach ($sample in 'WpfBindingDiagnosticSample', 'AvaloniaBindingSample') {
        $source = Join-Path $RepoRoot "tests/Fixtures/$sample"
        $target = Join-Path $consumers $sample
        New-Item -ItemType Directory -Path $target -Force | Out-Null
        foreach ($file in Get-ChildItem -LiteralPath $source -File) {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $target $file.Name) -Force
        }
    }
    # 共享探针源码按原相对位置摆放：消费方 csproj 的 ../VisualProbes/ 引用必须照常解析。
    $probeSource = Join-Path $RepoRoot 'tests/Fixtures/VisualProbes'
    $probeTarget = Join-Path $consumers 'VisualProbes'
    New-Item -ItemType Directory -Path $probeTarget -Force | Out-Null
    foreach ($file in Get-ChildItem -LiteralPath $probeSource -File) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $probeTarget $file.Name) -Force
    }

    $wpfVersion = $packageVersions['SharpSight.Agent.Wpf']
    $wpfConsumerProj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFrameworks>net8.0-windows;net10.0-windows</TargetFrameworks>
    <UseWPF>true</UseWPF>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AssemblyName>WpfBindingDiagnosticSample</AssemblyName>
    <RootNamespace>WpfBindingDiagnosticSample</RootNamespace>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SharpSight.Agent.Wpf" Version="$wpfVersion" />
    <Compile Include="../VisualProbes/WpfVisualProbes.cs" Link="VisualProbes/WpfVisualProbes.cs" />
    <Page Include="../VisualProbes/WpfDeferredResources.xaml" Link="VisualProbes/WpfDeferredResources.xaml" />
  </ItemGroup>
</Project>
"@
    Set-Content -LiteralPath (Join-Path $consumers 'WpfBindingDiagnosticSample/WpfBindingDiagnosticSample.csproj') -Value $wpfConsumerProj -Encoding utf8NoBOM

    $avaVersion = $packageVersions['SharpSight.Agent.Avalonia']
    $avaConsumerProj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AssemblyName>AvaloniaBindingSample</AssemblyName>
    <RootNamespace>AvaloniaBindingSample</RootNamespace>
    <AvaloniaVersion Condition="'`$(AvaloniaVersion)' == ''">12.2.1</AvaloniaVersion>
    <IsAvalonia12 Condition="`$([MSBuild]::VersionGreaterThanOrEquals('`$(AvaloniaVersion)', '12.0.0'))">true</IsAvalonia12>
    <DefineConstants Condition="'`$(IsAvalonia12)' == 'true'">`$(DefineConstants);AVA12</DefineConstants>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Avalonia" Version="`$(AvaloniaVersion)" />
    <PackageReference Include="Avalonia.Win32" Version="`$(AvaloniaVersion)" />
    <PackageReference Include="Avalonia.Skia" Version="`$(AvaloniaVersion)" />
    <PackageReference Include="Avalonia.HarfBuzz" Version="`$(AvaloniaVersion)" Condition="'`$(IsAvalonia12)' == 'true'" />
    <PackageReference Include="Avalonia.Themes.Fluent" Version="`$(AvaloniaVersion)" />
    <PackageReference Include="Avalonia.Fonts.Inter" Version="`$(AvaloniaVersion)" />
    <PackageReference Include="SharpSight.Agent.Avalonia" Version="$avaVersion" />
    <Compile Include="../VisualProbes/AvaloniaVisualProbes.cs" Link="VisualProbes/AvaloniaVisualProbes.cs" />
  </ItemGroup>
</Project>
"@
    Set-Content -LiteralPath (Join-Path $consumers 'AvaloniaBindingSample/AvaloniaBindingSample.csproj') -Value $avaConsumerProj -Encoding utf8NoBOM

    $globalPackages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
    $globalPackages = [IO.Path]::GetFullPath($globalPackages)
    $nugetConfig = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="phase03-local" value="$($packages -replace '\\', '/')" />
    <add key="global-cache" value="$($globalPackages -replace '\\', '/')" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="phase03-local"><package pattern="SharpSight.Agent.*" /></packageSource>
    <packageSource key="global-cache"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@
    Set-Content -LiteralPath (Join-Path $consumers 'NuGet.Config') -Value $nugetConfig -Encoding utf8NoBOM

    # 3) 隔离缓存构建五格：缓存内旧 SharpSight 字节先清掉，确保本次 feed 字节被消费。
    $cache = Join-Path $WorkPath 'package-cache'
    New-Item -ItemType Directory -Path $cache -Force | Out-Null
    Get-ChildItem -LiteralPath $cache -Directory -Filter 'sharpsight.agent.*' -ErrorAction SilentlyContinue |
        Remove-Item -Recurse -Force
    $env:NUGET_PACKAGES = $cache

    $artifacts = [ordered]@{}
    $wpfConsumer = Join-Path $consumers 'WpfBindingDiagnosticSample/WpfBindingDiagnosticSample.csproj'
    foreach ($tfm in 'net8.0-windows', 'net10.0-windows') {
        $output = Join-Path $ArtifactsPath "wpf/$tfm"
        if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
        Invoke-Checked "build-wpf-$tfm" dotnet @('build', $wpfConsumer, '-c', 'Release',
            '--artifacts-path', $output, '-f', $tfm, '-m:1')
        $exe = @(Get-ChildItem -LiteralPath (Join-Path $output 'bin') -Recurse -File -Filter 'WpfBindingDiagnosticSample.exe')
        if ($exe.Count -ne 1) { throw "夹具 exe 缺失或不唯一（找到 $($exe.Count) 个）：$output" }
        $artifacts["wpf/$tfm"] = New-ArtifactEntry $exe[0].FullName
        Write-Log "生成: $($exe[0].FullName)"
    }

    $avaConsumer = Join-Path $consumers 'AvaloniaBindingSample/AvaloniaBindingSample.csproj'
    foreach ($version in $AvaloniaVersions) {
        $output = Join-Path $ArtifactsPath "avalonia/$version"
        if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
        Invoke-Checked "build-avalonia-$version" dotnet @('build', $avaConsumer, '-c', 'Release',
            '--artifacts-path', $output, "-p:AvaloniaVersion=$version", '-m:1')
        $exe = @(Get-ChildItem -LiteralPath (Join-Path $output 'bin') -Recurse -File -Filter 'AvaloniaBindingSample.exe')
        if ($exe.Count -ne 1) { throw "夹具 exe 缺失或不唯一（找到 $($exe.Count) 个）：$output" }
        $artifacts["avalonia/$version"] = New-ArtifactEntry $exe[0].FullName
        Write-Log "生成: $($exe[0].FullName)"
    }

    foreach ($key in @($artifacts.Keys)) {
        $probe = Get-Probe (Join-Path $ArtifactsPath $artifacts[$key]['exe'])
        $artifacts[$key]['probe'] = $probe
        Assert-Probe $artifacts[$key] $key
    }

    # 构建后复算：与构建前不等说明构建期间源码被改（产物混合来源），拒绝盖章并保持无收据状态。
    $FingerprintAfter = Get-SourceFingerprint
    if ($FingerprintAfter -ne $FingerprintBefore) {
        throw "构建期间源码发生变更（前 $FingerprintBefore ≠ 后 $FingerprintAfter）：产物可能混合来源，拒绝写入收据。请待源码稳定后重新构建。"
    }

    $packageEvidence = [ordered]@{}
    foreach ($id in 'SharpSight.Agent.Core', 'SharpSight.Agent.Wpf', 'SharpSight.Agent.Avalonia') {
        $nupkg = $packageVersions["$id.nupkg"]
        $packageEvidence[$id] = [ordered]@{ nupkg = $nupkg; sha256 = (Get-FileSha256 $nupkg); version = $packageVersions[$id] }
    }

    $receipt = [ordered]@{
        schema            = 1
        accessPath        = 'nuget'
        builtAtUtc        = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        sourceFingerprint = $FingerprintAfter
        packages          = $packageEvidence
        artifacts         = $artifacts
    }
    $tempPath = $ReceiptPath + '.tmp'
    [System.IO.File]::WriteAllText($tempPath, ($receipt | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tempPath -Destination $ReceiptPath -Force
    Write-Log "来源收据: $ReceiptPath"
    Write-Log 'NuGet 消费夹具矩阵构建完成。'
    exit 0
} catch {
    Write-Log "失败：$($_.Exception.Message)"
    Write-Host ($_ | Out-String)
    exit 1
}
