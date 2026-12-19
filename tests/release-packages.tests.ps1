$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../scripts/release-policy.ps1"

function Assert-Rejected([scriptblock]$Run, [string]$Reason) {
    try { & $Run }
    catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "未阻断：$Reason"
}

$previous = [ordered]@{
    'SharpSight.Agent.Core' = '0.2.0'
    'SharpSight.Agent.Wpf' = '0.2.0'
    'SharpSight.Agent.Avalonia' = '0.2.0'
    DotNetDebuggerMcp = '2.6.0'
}
foreach ($changed in @('DotNetDebuggerMcp', 'SharpSight.Agent.Core', 'SharpSight.Agent.Wpf',
        'SharpSight.Agent.Avalonia', 'SharpSight.Agent.Core,DotNetDebuggerMcp', ($previous.Keys -join ','))) {
    $current = @{} + $previous
    foreach ($id in $changed.Split(',')) {
        $current[$id] = if ($id -eq 'DotNetDebuggerMcp') { '2.6.1' } else { '0.2.1' }
    }
    $actual = Get-ReleasePackages $previous $current 'v2.6.1' @()
    if (($actual -join ',') -ne $changed) { throw "应只发布 $changed，实际 $actual" }
}
Assert-Rejected { Get-ReleasePackages $previous $previous 'v2.6.1' @() } '没有升版'
Assert-Rejected { Get-ReleasePackages $previous $previous 'v2.6.1' @('src/SharpSight.Agent.Wpf/Foo.cs') } 'SharpSight.Agent.Wpf 未升版'
Assert-Rejected { Get-ReleasePackages $previous $previous 'v2.6.1' @('src/DotNetDebugger.Session/Foo.cs') } 'DotNetDebuggerMcp 未升版'
$current = @{} + $previous
$current.DotNetDebuggerMcp = '2.6.2'
Assert-Rejected { Get-ReleasePackages $previous $current 'v2.6.1' @() } '宿主版本'
$current.DotNetDebuggerMcp = '2.5.0'
Assert-Rejected { Get-ReleasePackages $previous $current 'v2.6.1' @() } '版本回退'
Assert-Rejected { Assert-PackageOrigin 'Core' 'old' 'new' } '来源提交'
Assert-PackageOrigin 'Core' 'new' 'new'
Assert-CoreDependency '0.2.0' '0.2.1'
Assert-Rejected { Assert-CoreDependency '[0.2.0]' '0.2.1' } 'Core 依赖'
Assert-Rejected { Assert-CoreDependency '0.2.2' '0.2.1' } 'Core 依赖'
Write-Host '独立发版、组合发版、漏升版、回退、来源和依赖检查通过。'
