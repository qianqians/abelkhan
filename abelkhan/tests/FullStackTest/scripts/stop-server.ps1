<#
用法：powershell -ExecutionPolicy Bypass -File scripts\stop-server.ps1

按 logs\<name>.pid 停掉 start-server.ps1 拉起的进程（logic-2 / logic-1 / gate / redis / consul）。
#>
$ErrorActionPreference = 'SilentlyContinue'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Root      = Split-Path -Parent $ScriptDir
$LogDir    = Join-Path $Root 'logs'

foreach ($name in @('logic-2', 'logic-1', 'gate', 'redis', 'consul')) {
    $pidFile = Join-Path $LogDir "$name.pid"
    if (-not (Test-Path $pidFile)) { continue }

    $procId = (Get-Content $pidFile | Select-Object -First 1).Trim()
    if ($procId -match '^\d+$') {
        $proc = Get-Process -Id ([int]$procId) -ErrorAction SilentlyContinue
        if ($proc) {
            Stop-Process -Id $proc.Id -Force
            Write-Host ("[stop] {0} pid={1}" -f $name, $procId)
        }
    }

    Remove-Item $pidFile -Force
}

Write-Host '[stop] done'
