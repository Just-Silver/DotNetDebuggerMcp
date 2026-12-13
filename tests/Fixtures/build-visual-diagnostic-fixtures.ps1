# 构建 phase03 视觉诊断夹具矩阵：WPF 双 TFM 与 Avalonia 多版本各自独立 --artifacts-path 隔离构建，
# 产物落 <ArtifactsPath>/wpf/<tfm>/、<ArtifactsPath>/avalonia/<version>/；
# 五个变体全部成功且源码指纹构建前后一致才写顶层 fixture-provenance.json（先删后写，缺证即拒绝）。
# 用法：pwsh -File tests/Fixtures/build-visual-diagnostic-fixtures.ps1 -ArtifactsPath <产物根>
param(
    [Parameter(Mandatory = $true)]
    [string]$ArtifactsPath,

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

New-Item -ItemType Directory -Path $ArtifactsPath -Force | Out-Null

# 日志取新名并绕开已存在文件：phase03 既有日志不可覆盖。
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$LogPath = Join-Path $ArtifactsPath "phase03-fixture-matrix-$stamp.log"
$suffix = 0
while (Test-Path -LiteralPath $LogPath) {
    $suffix++
    $LogPath = Join-Path $ArtifactsPath "phase03-fixture-matrix-$stamp-$suffix.log"
}
[IO.File]::WriteAllText($LogPath, '')

function Write-Log([string]$Message) {
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Write-Host $line
    Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
}

# MSBuild 隔离：强制独立节点；MSBUILDDEBUGPATH 只沿用环境既有值，未设置时不主动开启。
$env:MSBUILDNOINPROCNODE = '1'
$msbuildDebugPath = [Environment]::GetEnvironmentVariable('MSBUILDDEBUGPATH')

Write-Log "产物根: $ArtifactsPath"
Write-Log "日志: $LogPath"
Write-Log "AvaloniaVersions: $($AvaloniaVersions -join ', ')"
Write-Log 'MSBUILDNOINPROCNODE=1'
if ($msbuildDebugPath) { Write-Log "MSBUILDDEBUGPATH=$msbuildDebugPath" } else { Write-Log 'MSBUILDDEBUGPATH: 环境未设置' }

$ReceiptPath = Join-Path $ArtifactsPath 'fixture-provenance.json'
# 收据先删后写：构建中途失败不会留下看似有效的旧收据。
if (Test-Path -LiteralPath $ReceiptPath) { Remove-Item -LiteralPath $ReceiptPath }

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

function Invoke-DotnetBuild([string]$Project, [string]$Output, [string[]]$Options) {
    $arguments = @('build', $Project, '-c', 'Release', '--artifacts-path', $Output) + $Options
    Write-Log "dotnet $($arguments -join ' ')"
    # 捕获期间放开 EAP：stderr 重定向出的 ErrorRecord 不中断流程，成败只看显式退出码。
    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $global:LASTEXITCODE = $null
    try {
        $lines = @(dotnet @arguments 2>&1)
        $exit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousEap
    }
    foreach ($line in $lines) { Write-Log "  $line" }
    if ($null -eq $exit -or $exit -ne 0) { throw "夹具构建失败（exit=$exit）：$Project" }
}

function Get-BuiltExe([string]$Output, [string]$Project) {
    $name = [IO.Path]::GetFileNameWithoutExtension($Project) + '.exe'
    $binRoot = Join-Path $Output 'bin'
    if (-not (Test-Path -LiteralPath $binRoot)) { throw "构建未产出 bin 目录：$binRoot" }
    $found = @(Get-ChildItem -LiteralPath $binRoot -Recurse -File -Filter $name)
    if ($found.Count -ne 1) { throw "夹具 exe 缺失或不唯一（找到 $($found.Count) 个）：$binRoot" }
    return $found[0].FullName
}

function Get-Probe([string]$ExePath) {
    $dir = Split-Path $ExePath -Parent
    $base = [IO.Path]::GetFileNameWithoutExtension($ExePath)
    $runtimeConfigPath = Join-Path $dir "$base.runtimeconfig.json"
    $depsPath = Join-Path $dir "$base.deps.json"
    if (-not (Test-Path -LiteralPath $runtimeConfigPath)) { throw "缺少 runtimeconfig：$runtimeConfigPath" }
    if (-not (Test-Path -LiteralPath $depsPath)) { throw "缺少 deps.json：$depsPath" }

    $runtimeConfig = Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json
    # 框架依赖应用可能给单个 framework、多框架 frameworks 数组或自包含 includedFrameworks，三种都要认。
    $frameworks = @()
    if ($runtimeConfig.runtimeOptions.framework) { $frameworks += $runtimeConfig.runtimeOptions.framework }
    if ($runtimeConfig.runtimeOptions.frameworks) { $frameworks += @($runtimeConfig.runtimeOptions.frameworks) }
    if ($runtimeConfig.runtimeOptions.includedFrameworks) { $frameworks += @($runtimeConfig.runtimeOptions.includedFrameworks) }
    $frameworks = @($frameworks | Where-Object { $_.name })
    if ($frameworks.Count -eq 0) { throw "runtimeconfig 缺少 framework 信息：$runtimeConfigPath" }

    $deps = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
    if ($null -eq $deps.libraries) { throw "deps.json 缺少 libraries：$depsPath" }
    $packages = [ordered]@{}
    foreach ($property in $deps.libraries.PSObject.Properties) {
        if ($property.Value.type -ne 'package') { continue }
        $separator = $property.Name.LastIndexOf('/')
        if ($separator -lt 1) { throw "deps.json 包条目格式异常：$($property.Name)" }
        $packages[$property.Name.Substring(0, $separator)] = $property.Name.Substring($separator + 1)
    }

    return [ordered]@{
        tfm        = $runtimeConfig.runtimeOptions.tfm
        frameworks = @($frameworks | ForEach-Object { [ordered]@{ name = $_.name; version = $_.version } })
        packages   = $packages
    }
}

function New-ArtifactEntry([string]$ExePath) {
    $exeDir = Split-Path $ExePath -Parent
    $files = [ordered]@{}
    foreach ($file in Get-ChildItem -LiteralPath $exeDir -File) {
        $relative = $file.FullName.Substring($ArtifactsPath.Length + 1) -replace '\\', '/'
        $files[$relative] = Get-FileSha256 $file.FullName
    }
    $exeRelative = $ExePath.Substring($ArtifactsPath.Length + 1) -replace '\\', '/'
    if (-not $files.Contains($exeRelative)) { throw "夹具 exe 不在产物清单中：$exeRelative" }
    return [ordered]@{ exe = $exeRelative; files = $files; probe = (Get-Probe $ExePath) }
}

function Get-PinnedAvaloniaPackages([string]$ProjectPath) {
    $content = Get-Content -LiteralPath $ProjectPath -Raw
    $ids = [Collections.Generic.List[string]]::new()
    foreach ($match in [regex]::Matches($content, '<PackageReference\b[^>]*>')) {
        $tag = $match.Value
        # 只收随 $(AvaloniaVersion) 联动的直接引用；传递依赖（如 Avalonia.Angle.Windows.Natives）版本独立，不参与矩阵核对。
        if (-not $tag.Contains('Version="$(AvaloniaVersion)"')) { continue }
        $include = [regex]::Match($tag, 'Include="([^"]+)"')
        if (-not $include.Success) { throw "PackageReference 缺少 Include：$tag" }
        $ids.Add($include.Groups[1].Value)
    }
    if ($ids.Count -eq 0 -or -not $ids.Contains('Avalonia')) {
        throw "未能从 $ProjectPath 解析随 $(AvaloniaVersion) 联动的包引用。"
    }
    return $ids.ToArray()
}

function Assert-Probe($Entry, [string]$ExpectedFrameworkName, [string]$Tfm, [string]$ExpectedAvaloniaVersion, [string[]]$PinnedPackageIds) {
    $probe = $Entry['probe']
    $exe = $Entry['exe']
    $tfmMatch = [regex]::Match($Tfm, '^net(\d+)')
    if (-not $tfmMatch.Success) { throw "无法解析 TFM：$Tfm" }
    $major = $tfmMatch.Groups[1].Value

    $matched = @($probe.frameworks | Where-Object { $_.name -eq $ExpectedFrameworkName })
    if ($matched.Count -eq 0) {
        $actual = @($probe.frameworks | ForEach-Object { "$($_.name)/$($_.version)" }) -join ', '
        throw "框架探测不符（期望 $ExpectedFrameworkName，实际 $actual）：$exe"
    }
    foreach ($framework in $matched) {
        if ($framework.version -notlike "$major.*") {
            throw "运行时框架版本与 TFM 不符（$Tfm 期望 $major.*，实际 $($framework.version)）：$exe"
        }
    }

    $avaloniaIds = @($probe.packages.Keys | Where-Object { $_ -eq 'Avalonia' -or $_.StartsWith('Avalonia.') })
    if ($ExpectedAvaloniaVersion) {
        $expectedVersion = [version]$ExpectedAvaloniaVersion
        foreach ($id in $PinnedPackageIds) {
            # HarfBuzz 由 IsAvalonia12 条件引入：12.x 必须带该包，11.x 必须不带，其余固定引用必须同版本存在。
            $expectPresent = -not ($id -eq 'Avalonia.HarfBuzz' -and $expectedVersion -lt [version]'12.0.0')
            $present = $probe.packages.Contains($id)
            if ($expectPresent -and -not $present) { throw "deps.json 缺少夹具引用的包 $id：$exe" }
            if (-not $expectPresent -and $present) { throw "Avalonia $ExpectedAvaloniaVersion 不应包含 $id：$exe" }
            if ($expectPresent -and $probe.packages[$id] -ne $ExpectedAvaloniaVersion) {
                throw "Avalonia 包版本不符：$id=$($probe.packages[$id])，期望 $ExpectedAvaloniaVersion（$exe）"
            }
        }
    } elseif ($avaloniaIds.Count -gt 0) {
        throw "WPF 产物不应包含 Avalonia 包（$($avaloniaIds -join ', ')）：$exe"
    }
}

function Assert-MatrixExeCount([string]$ProjectName, [int]$Expected) {
    $found = @(Get-ChildItem -LiteralPath $ArtifactsPath -Recurse -File -Filter "$ProjectName.exe" |
        Where-Object { $_.FullName -notmatch '[\\/]obj[\\/]' })
    if ($found.Count -ne $Expected) {
        throw "矩阵 exe 数量不符（$ProjectName 期望 $Expected，实际 $($found.Count)）：可能存在陈旧产物或布局变更，改用干净产物根。"
    }
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '未找到 dotnet CLI。' }

try {
    $FingerprintBefore = Get-SourceFingerprint
    Write-Log "来源指纹（构建前）：$FingerprintBefore"

    $wpfProject = Join-Path $PSScriptRoot 'WpfBindingDiagnosticSample/WpfBindingDiagnosticSample.csproj'
    $avaloniaProject = Join-Path $PSScriptRoot 'AvaloniaBindingSample/AvaloniaBindingSample.csproj'
    foreach ($project in @($wpfProject, $avaloniaProject)) {
        if (-not (Test-Path -LiteralPath $project)) { throw "夹具项目不存在：$project" }
    }
    if ((Get-Content -LiteralPath $avaloniaProject -Raw) -notmatch '<TargetFramework>([^<]+)</TargetFramework>') {
        throw "无法从 $avaloniaProject 解析 TargetFramework。"
    }
    $avaloniaTfm = $Matches[1]
    $pinnedAvaloniaPackages = Get-PinnedAvaloniaPackages -ProjectPath $avaloniaProject
    Write-Log "Avalonia 版本联动包: $($pinnedAvaloniaPackages -join ', ')"

    $artifacts = [ordered]@{}
    $exePaths = [Collections.Generic.List[string]]::new()

    foreach ($tfm in 'net8.0-windows', 'net10.0-windows') {
        $output = Join-Path $ArtifactsPath "wpf/$tfm"
        Invoke-DotnetBuild -Project $wpfProject -Output $output -Options @('-f', $tfm)
        $exe = Get-BuiltExe -Output $output -Project $wpfProject
        $entry = New-ArtifactEntry -ExePath $exe
        Assert-Probe -Entry $entry -ExpectedFrameworkName 'Microsoft.WindowsDesktop.App' -Tfm $tfm -ExpectedAvaloniaVersion $null
        $artifacts["wpf/$tfm"] = $entry
        $exePaths.Add($exe)
        Write-Log "生成: $exe"
    }

    foreach ($version in $AvaloniaVersions) {
        $output = Join-Path $ArtifactsPath "avalonia/$version"
        Invoke-DotnetBuild -Project $avaloniaProject -Output $output -Options @("-p:AvaloniaVersion=$version")
        $exe = Get-BuiltExe -Output $output -Project $avaloniaProject
        $entry = New-ArtifactEntry -ExePath $exe
        Assert-Probe -Entry $entry -ExpectedFrameworkName 'Microsoft.NETCore.App' -Tfm $avaloniaTfm -ExpectedAvaloniaVersion $version -PinnedPackageIds $pinnedAvaloniaPackages
        $artifacts["avalonia/$version"] = $entry
        $exePaths.Add($exe)
        Write-Log "生成: $exe"
    }

    Assert-MatrixExeCount -ProjectName 'WpfBindingDiagnosticSample' -Expected 2
    Assert-MatrixExeCount -ProjectName 'AvaloniaBindingSample' -Expected $AvaloniaVersions.Count
    $uniqueExes = @($exePaths | Select-Object -Unique)
    if ($uniqueExes.Count -ne $exePaths.Count) { throw '矩阵 exe 路径存在重复。' }

    # 构建后复算：与构建前不等说明构建期间源码被改（产物混合来源），拒绝盖章并保持无收据状态。
    $FingerprintAfter = Get-SourceFingerprint
    if ($FingerprintAfter -ne $FingerprintBefore) {
        throw "构建期间源码发生变更（前 $FingerprintBefore ≠ 后 $FingerprintAfter）：产物可能混合来源，拒绝写入收据。请待源码稳定后重新构建。"
    }

    $receipt = [ordered]@{
        schema            = 1
        builtAtUtc        = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        sourceFingerprint = $FingerprintAfter
        artifacts         = $artifacts
    }
    $tempPath = $ReceiptPath + '.tmp'
    [System.IO.File]::WriteAllText($tempPath, ($receipt | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tempPath -Destination $ReceiptPath -Force
    Write-Log "来源收据: $ReceiptPath"
    Write-Log '夹具矩阵构建完成。'
} catch {
    Write-Log "失败：$($_.Exception.Message)"
    Write-Host ($_ | Out-String)
    exit 1
}
