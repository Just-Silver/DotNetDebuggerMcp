param(
    [Parameter(Mandatory)][string]$Tag,
    [string]$Output = 'artifacts/release'
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/release-policy.ps1"

function Invoke-ReleaseGit {
    $result = git @args
    if ($LASTEXITCODE) { throw "git $args 失败" }
    $result
}

function Read-PackageMetadata([string]$File) {
    $archive = [IO.Compression.ZipFile]::OpenRead($File)
    try {
        $entries = @($archive.Entries | Where-Object FullName -Match '^[^/]+\.nuspec$')
        if ($entries.Count -ne 1) { throw "包清单数量错误：$File" }
        $reader = [IO.StreamReader]::new($entries[0].Open())
        try { ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
    } finally { $archive.Dispose() }
}

function Get-OfficialPackage([string]$Id, [string]$Version, [string]$Destination) {
    $key = $Id.ToLowerInvariant()
    $uri = "https://api.nuget.org/v3-flatcontainer/$key/$Version/$key.$Version.nupkg"
    $response = Invoke-WebRequest -Uri $uri -OutFile $Destination -PassThru -SkipHttpErrorCheck
    if ($response.StatusCode -eq 404) {
        Remove-Item -LiteralPath $Destination -ErrorAction SilentlyContinue
        return $false
    }
    if ($response.StatusCode -ne 200) { throw "NuGet 查询失败：$uri HTTP $($response.StatusCode)" }
    return $true
}

$revision = Invoke-ReleaseGit rev-parse HEAD
if ($env:GITHUB_SHA -and $env:GITHUB_SHA -ne $revision) { throw '工作区与触发提交不一致' }
$tags = Invoke-ReleaseGit tag --merged 'HEAD^' --sort=-version:refname
$baseline = $tags | Where-Object { $_ -cmatch '^v\d+\.\d+\.\d+$' } | Select-Object -First 1
if (!$baseline) { throw '缺少上一正式标签，请获取完整 Git 历史' }
$versions = [ordered]@{}
$previous = [ordered]@{}
foreach ($id in 'SharpSight.Agent.Core', 'SharpSight.Agent.Wpf', 'SharpSight.Agent.Avalonia', 'DotNetDebuggerMcp') {
    $project = "src/$id/$id.csproj"
    $versions[$id] = ([xml](Get-Content -Raw $project)).Project.PropertyGroup.Version | Where-Object { $_ }
    $previous[$id] = ([xml]((Invoke-ReleaseGit show "${baseline}:$project") -join "`n")).Project.PropertyGroup.Version | Where-Object { $_ }
}
$server = Get-Content -Raw src/DotNetDebuggerMcp/.mcp/server.json | ConvertFrom-Json
if ($server.version -ne $versions.DotNetDebuggerMcp -or $server.packages[0].version -ne $versions.DotNetDebuggerMcp) {
    throw '宿主项目与 MCP 清单版本不一致'
}
$paths = @(Invoke-ReleaseGit diff --no-renames --name-only $baseline -- src)
$batch = @(Get-ReleasePackages $previous $versions $Tag $paths)
if ([version]$Tag.Substring(1) -le [version]$baseline.Substring(1)) { throw "发布标签必须高于 $baseline" }
Write-Host "相对 $baseline，本批发布：$($batch -join ', ')"

$root = [IO.Path]::GetFullPath($Output)
if (Test-Path $root) { throw "请使用新的产物目录：$root" }
foreach ($dir in 'packages', 'assets', 'push', 'payload') {
    New-Item -ItemType Directory -Path "$root/$dir" | Out-Null
}
$payloads = @{
    'SharpSight.Agent.Core' = 'SharpSight.Agent.Core.dll'
    'SharpSight.Agent.Wpf' = 'agents/wpf/SharpSight.Agent.Wpf.dll'
    'SharpSight.Agent.Avalonia' = 'agents/avalonia/SharpSight.Agent.Avalonia.dll'
}
foreach ($id in $versions.Keys) {
    $isHost = $id -eq 'DotNetDebuggerMcp'
    if ($isHost -and $id -notin $batch) { continue }
    $version = $versions[$id]
    $name = "$id.$version.nupkg"
    $file = "$root/packages/$name"
    $published = Get-OfficialPackage $id $version $file
    if (!$published) {
        if ($id -notin $batch) { throw "未找到应复用的正式包 $name" }
        $options = @()
        if ($isHost) {
            $options = @("-p:ReleaseAgentPayload=$root/payload", "-p:PackageReleaseNotes=https://github.com/Just-Silver/DotNetDebuggerMcp/releases/tag/$Tag")
        }
        dotnet pack "src/$id/$id.csproj" -c Release -o "$root/packages" @options
        if ($LASTEXITCODE) { throw "打包失败：$id" }
    }
    $metadata = Read-PackageMetadata $file
    $commit = $metadata.repository.commit
    if ($metadata.id -ne $id -or $metadata.version -ne $version -or
        $metadata.repository.url -ne 'https://github.com/Just-Silver/DotNetDebuggerMcp.git' -or $commit -notmatch '^[0-9a-f]{40}$') {
        throw "包标识、版本或仓库来源无效：$name"
    }
    if ($id -in $batch) {
        Assert-PackageOrigin $id $commit $revision
    } else {
        Invoke-ReleaseGit merge-base --is-ancestor $commit $baseline
        $source = Invoke-ReleaseGit diff --name-only $commit $baseline -- "src/$id" ":(exclude)src/$id/AGENTS.md"
        if ($source) { throw "$name 与正式来源 $commit 不一致：$source" }
    }
    Write-Host "$name 来源 $commit"
    if (!$isHost) {
        if ($id -ne 'SharpSight.Agent.Core') {
            $deps = @($metadata.SelectNodes(".//*[local-name()='dependency' and @id='SharpSight.Agent.Core']"))
            if (!$deps.Count) { throw "$id 未声明 Core 依赖" }
            foreach ($dep in $deps) { Assert-CoreDependency $dep.version $versions['SharpSight.Agent.Core'] }
        }
        $archive = [IO.Compression.ZipFile]::OpenRead($file)
        try {
            $dll = @($archive.Entries | Where-Object FullName -Like "lib/*/$id.dll")
            if ($dll.Count -ne 1) { throw "$id 的载荷缺失或存在多个目标框架" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($dll[0], "$root/payload/$id.dll")
        } finally { $archive.Dispose() }
    }
    if ($id -in $batch) {
        Copy-Item $file "$root/assets/"
        if (!$published) { Copy-Item $file "$root/push/" }
    }
}

if ('DotNetDebuggerMcp' -in $batch) {
    $archive = [IO.Compression.ZipFile]::OpenRead("$root/assets/DotNetDebuggerMcp.$($versions.DotNetDebuggerMcp).nupkg")
    try {
        $names = $archive.Entries.FullName
        foreach ($entry in 'THIRD_PARTY_NOTICES.md', 'tools/net10.0/any/agents/SharpSight.Agent.StartupHook.dll',
                'tools/net10.0/any/runtimes/win-x64/native/dbgshim.dll') {
            if ($entry -notin $names) { throw "宿主缺少 $entry" }
        }
        if ($names -match '(^|/)wwwroot/|staticwebassets|web\.config$') { throw '宿主含有 Web 残留' }
        foreach ($id in $payloads.Keys) {
            $path = 'tools/net10.0/any/' + $payloads[$id]
            if (@($names -eq $path).Count -ne 1) { throw "宿主载荷缺失或重复：$path" }
            $stream = $archive.GetEntry($path).Open()
            try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash } finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash "$root/payload/$id.dll").Hash) { throw "$id 内嵌载荷不一致" }
            Write-Host "$id 载荷 SHA-256 一致：$hash"
        }
    } finally { $archive.Dispose() }
}
