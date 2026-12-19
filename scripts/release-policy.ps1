function Get-ReleasePackages($Previous, $Current, [string]$Tag, [string[]]$ChangedPaths) {
    $versionPattern = '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'
    if (-not $Tag.StartsWith('v') -or $Tag.Substring(1) -notmatch $versionPattern) { throw "无效发布标签 $Tag" }
    $changed = foreach ($path in $ChangedPaths) {
        if ($path -match '/AGENTS\.md$') { continue }
        if ($path -match '^src/(SharpSight\.Agent\.(Core|Wpf|Avalonia))/') { $Matches[1] }
        elseif ($path -match '^src/(DotNetDebuggerMcp|DotNetDebugger\.(Decompiler|Engine|Session)|SharpSight\.Agent\.StartupHook)/') { 'DotNetDebuggerMcp' }
    }
    $packages = foreach ($id in $Previous.Keys) {
        $version = $Current[$id]
        if ($version -notmatch $versionPattern -or $Previous[$id] -notmatch $versionPattern) { throw "$id 版本无效" }
        if ([version]$version -lt [version]$Previous[$id]) { throw "$id 版本回退" }
        if ($version -eq $Previous[$id]) {
            if ($id -in $changed) { throw "$id 未升版，但其源文件已变化" }
            continue
        }
        if ($id -eq 'DotNetDebuggerMcp' -and "v$version" -cne $Tag) { throw "宿主版本 $version 与 $Tag 不一致" }
        $id
    }
    if (!$packages) { throw '没有升版的包' }
    $packages
}

function Assert-PackageOrigin([string]$Id, [string]$Commit, [string]$Expected) {
    if (!$Expected -or $Commit -ne $Expected) { throw "$Id 来源提交不匹配，期望 $Expected，实际 $Commit" }
}

function Assert-CoreDependency([string]$Range, [string]$Version) {
    if (!('NuGet.Versioning.VersionRange' -as [type])) {
        $sdk = dotnet --version
        $location = dotnet --list-sdks | Where-Object { $_.StartsWith("$sdk [") }
        if ($location -notmatch '^\S+ \[(.+)\]$') { throw "找不到 .NET SDK $sdk" }
        Add-Type -Path (Join-Path $Matches[1] $sdk 'NuGet.Versioning.dll')
    }
    if (!$Range -or ![NuGet.Versioning.VersionRange]::Parse($Range).Satisfies([NuGet.Versioning.NuGetVersion]::Parse($Version))) {
        throw "Core 依赖 $Range 与 $Version 不兼容"
    }
}
