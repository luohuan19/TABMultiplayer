#requires -Version 5.1
# Save a small, local evidence file. Do not copy or upload the full game log.
param([ValidateRange(1, 64)][int]$Recent = 1)
$ErrorActionPreference = 'Stop'

try {
    $source = Join-Path $PSScriptRoot 'FiveSeatExport.cs'
    Add-Type -TypeDefinition ([IO.File]::ReadAllText($source)) -Language CSharp
    $record = [FiveSeatExport]::Read($Recent)
    $saved = $record.Save($PSScriptRoot)
    Write-Host "已保存到 $saved 。请只把这份文件私发给房主。"
} catch {
    Write-Host '导出失败。请确认 FiveSeatExport.cs 在脚本旁边，五人局已正常结束，你从开局一直在场，脚本目录可写且没有同名结果。可用 -Recent 2 选择倒数第二份日志。'
    exit 1
}
