# 卸载 Antigravity 自动清理计划任务
param(
    [string]$TaskName = "AntigravityAutoCleaner"
)

$ErrorActionPreference = "SilentlyContinue"
$task = Get-ScheduledTask -TaskName $TaskName
if ($task) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    Write-Host "[成功] 已卸载计划任务：$TaskName" -ForegroundColor Green
} else {
    Write-Host "[提示] 未找到名为 $TaskName 的计划任务。" -ForegroundColor Yellow
}
