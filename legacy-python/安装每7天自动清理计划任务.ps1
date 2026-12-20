# 注册 Windows 计划任务：每 7 天自动静默清理 Antigravity 垃圾（无需管理员权限）
param(
    [int]$IntervalDays = 7,
    [int]$MinReuseKeep = 1,
    [string]$TaskName = "AntigravityAutoCleaner"
)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$CleanerPy = Join-Path $ScriptDir "antigravity_cleaner.py"

if (-not (Test-Path $CleanerPy)) {
    throw "未找到 $CleanerPy"
}

# 优先使用 pythonw.exe 实现完全静默无黑窗运行
$PythonCmd = Get-Command python -ErrorAction Stop
$PythonDir = Split-Path -Parent $PythonCmd.Source
$PythonW = Join-Path $PythonDir "pythonw.exe"
if (-not (Test-Path $PythonW)) {
    $PythonW = $PythonCmd.Source
}

$Arguments = "`"$CleanerPy`" --auto --interval-days $IntervalDays --min-reuse-keep $MinReuseKeep"

$Action = New-ScheduledTaskAction -Execute $PythonW -Argument $Arguments -WorkingDirectory $ScriptDir

# 双触发器 + 脚本内部 state.json 7天冷却门控：
# 1) 用户登录延迟 30 秒检查（开机尚未打开反重力时是离线全量清理的最佳窗口）
# 2) 每天 04:00 检查（配合 StartWhenAvailable，避免笔记本合盖/关机错过固定周几）
# 未满 7 天时脚本 <50ms 自动跳过，绝不重复清理
$TriggerLogon = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
$TriggerLogon.Delay = "PT30S"
$TriggerDaily = New-ScheduledTaskTrigger -Daily -At "04:00"

$Settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 30) `
    -MultipleInstances IgnoreNew

$Principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Limited

Register-ScheduledTask `
    -TaskName $TaskName `
    -Action $Action `
    -Trigger @($TriggerLogon, $TriggerDaily) `
    -Settings $Settings `
    -Principal $Principal `
    -Description "每 $IntervalDays 天自动静默清理 Antigravity 归档会话、0复用子智能体、孤儿文件及浏览器缓存（离线全量、在线安全顺延）。" `
    -Force | Out-Null

Write-Host "[成功] 已注册 Windows 计划任务：$TaskName" -ForegroundColor Green
Write-Host "  执行程序：$PythonW"
Write-Host "  执行参数：$Arguments"
Write-Host "  调度机制：登录延迟 30s + 每日 04:00 轻量门控检查；满 $IntervalDays 天且反重力未运行时自动全量清理并弹出气泡通知。"
Write-Host "  运行日志：$(Join-Path $ScriptDir 'logs\auto_scheduler.log')"
