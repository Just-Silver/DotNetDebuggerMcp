# 源码静态护栏：原生物理输入、旧框架依赖和运行时诊断持久化。
# 与测试套件解耦（CI static-guards job 单次运行，不占测试分片）；-Root 可指向其它树，
# 供独立临时目录的负样本自测验证「违规确实失败、真实树通过」。
param(
    [string]$Root = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = 'Stop'

# 原生物理输入/焦点操纵 API：D35 后 src/ 无任何合法调用点（旧白名单文件已随 SharpSight.UiAutomation 移除）。
# 不含只读观测（GetCursorPos/GetForegroundWindow/WindowFromPoint），它们不产生系统输入。
$PhysicalInputTokens = @(
    'SetCursorPos', 'SendInput', 'keybd_event', 'mouse_event',
    'SetForegroundWindow', 'LockSetForegroundWindow', 'SetCapture', 'SetFocus',
    'AttachThreadInput', 'SetWindowsHookEx', 'BlockInput', 'InjectTouchInput',
    'InitializeTouchInjection', 'InjectSyntheticPointerInput', 'CreateSyntheticPointerDevice',
    'ActivateWindow', 'PerformPhysicalMouse', 'PerformClickPoint',
    'FlaUI', 'InputSimulator', 'Mouse.'
)

# 已移除的旧框架依赖：外部 UIA 栈与 D35 删除的能力库，出现在 .csproj（Package/ProjectReference）
# 或 .cs（using/类型引用）即回潮。System.Windows.Automation 不在其列——那是 WPF 公开 API
# （AutomationPeer/AutomationProperties），WpfActions 合法使用。
$LegacyDependencyTokens = @(
    'SharpSight.UiAutomation', 'SharpSight.Capture',
    'FlaUI', 'UIAutomationClient', 'UIAutomationCore', 'Interop.UIAutomation'
)

$DiagnosticStorageTokens = @('Sqlite', 'SQLite', 'File.WriteAll', 'File.AppendAll', 'File.Create', 'File.OpenWrite',
    'FileStream', 'StreamWriter', 'Directory.CreateDirectory')
$RuntimeAgentPath = '^SharpSight\.Agent\.(Core|Wpf|Avalonia)[\\/]'
$DiscoveryRecordPath = '^SharpSight\.Agent\.Core[\\/]Agent(Discovery|InitializationDiagnostics)\.cs$'
$PassiveVisualDiagnosticsPath = '^SharpSight\.Agent\.(Wpf|Avalonia)[\\/](Wpf|Avalonia)VisualDiagnostics\.cs$'
$PassiveVisualDiagnosticTokens = @('UpdateLayout(', 'ApplyTemplate(', 'Measure(', 'Arrange(', 'FindResource(',
    'TryFindResource(', 'TryGetResource(', 'ReadLocalValue(', 'GetLocalValueEnumerator(', 'GetBindingExpressionBase(',
    'GetValueStoreDiagnostic(', 'GetValue(', 'BindingFlags.NonPublic', 'Loaded', 'PlatformSettings', 'Application.Current')

$src = Join-Path $Root 'src'
if (-not (Test-Path $src)) {
    Write-Host "静态护栏失败：源码目录不存在 $src（-Root 指向的树没有 src/）"
    exit 2
}

$files = @(Get-ChildItem -Recurse -Path $src -Include *.cs, *.csproj -File |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' })
if ($files.Count -eq 0) {
    Write-Host "静态护栏失败：$src 下未找到任何 .cs/.csproj"
    exit 2
}

# 剥离注释与字符串字面量后再匹配：护栏盯的是调用点/引用点，注释与提示文案里提及 API 名不算违规。
# 多行结构（块注释、raw/verbatim 字符串）按原行数替换成等量换行，保持行号与原文件一致。
function Get-StrippedLines([string]$Path) {
    $raw = Get-Content -Path $Path -Raw
    if ($null -eq $raw) { return @() }
    $syntax = '(?<entry>\bEntryPoint\s*=\s*"[^"\r\n]*")|/\*[\s\S]*?\*/|//[^\r\n]*|(?<quotes>"{3,})[\s\S]*?\k<quotes>|@"(?:[^"]|"")*"|"(?:[^"\\\r\n]|\\.)*"'
    $raw = [regex]::Replace($raw, $syntax, {
        param($match)
        if ($match.Groups['entry'].Success) { return $match.Value }
        return " " + ("`n" * ([regex]::Matches($match.Value, "`n").Count))
    })
    return @($raw -split "`r?`n")
}

function Test-TokenHit([string]$Line, [string]$Token) {
    # 前置词边界：SetFocus 不命中 ISetFocus 之类更长标识符的一部分。
    return $Line -match ('(?<![A-Za-z0-9_])' + [regex]::Escape($Token))
}

$violations = New-Object System.Collections.Generic.List[string]

foreach ($file in $files) {
    $relative = [IO.Path]::GetRelativePath($Root, $file.FullName)
    if ($file.Extension -eq '.csproj') {
        $content = Get-Content -Path $file.FullName -Raw
        $content = [regex]::Replace($content, '<!--[\s\S]*?-->', '')
        $lines = @($content -split "`r?`n")
        $tokens = $LegacyDependencyTokens
    }
    else {
        $lines = Get-StrippedLines $file.FullName
        $tokens = $PhysicalInputTokens + $LegacyDependencyTokens
    }
    # 发现记录和初始化回执是启动接入协议的一部分。
    $projectRelative = [IO.Path]::GetRelativePath($src, $file.FullName)
    if ($projectRelative -match $RuntimeAgentPath -and $projectRelative -notmatch $DiscoveryRecordPath) {
        $tokens += $DiagnosticStorageTokens
    }
    if ($projectRelative -match $PassiveVisualDiagnosticsPath) {
        $tokens += $PassiveVisualDiagnosticTokens
    }
    for ($i = 0; $i -lt $lines.Count; $i++) {
        foreach ($token in $tokens) {
            if (Test-TokenHit $lines[$i] $token) {
                $violations.Add(('{0}:{1}: [{2}] {3}' -f $relative, ($i + 1), $token, $lines[$i].Trim()))
            }
        }
    }
}

if ($violations.Count -gt 0) {
    Write-Host "静态护栏失败：发现 $($violations.Count) 处禁止调用或依赖："
    $violations | ForEach-Object { Write-Host "  $_" }
    exit 1
}

Write-Host "静态护栏通过：扫描 $($files.Count) 个 .cs/.csproj（排除 bin/obj），包括被动 UI 诊断调用约束。"
exit 0
