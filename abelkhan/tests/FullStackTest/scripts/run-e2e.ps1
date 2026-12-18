<#
用法：powershell -ExecutionPolicy Bypass -File scriptsun-e2e.ps1 [-NoBuild] [-KeepServer]

一键端到端测试（双 logic 节点）：
  1. 起服务端：consul + redis(6380) + gate + logic-1(service=logic) + logic-2(service=logic2)
  2. 跑 stride 的无显示客户端：dotnet run --project stride/Abelkhan.Stride.Headless -- --scenario=all
     （smoke / 同 hub 顶号 / 跨 hub 顶号 / 跨 hub 迁移）
  3. 停服务端（-KeepServer 时保留，方便看日志）

退出码 = headless 的退出码（0 = 全部通过）。
#>
param(
    [switch]$NoBuild,
    [switch]$KeepServer
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Root      = Split-Path -Parent $ScriptDir
$Repo      = (Resolve-Path (Join-Path $Root '..\..\..')).Path
$Headless  = Join-Path $Repo 'stride\Abelkhan.Stride.Headless\Abelkhan.Stride.Headless.csproj'
$StartPs1  = Join-Path $ScriptDir 'start-server.ps1'
$StopPs1   = Join-Path $ScriptDir 'stop-server.ps1'

$startArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $StartPs1)
if ($NoBuild) { $startArgs += '-NoBuild' }
& powershell @startArgs
if ($LASTEXITCODE -ne 0) {
    Write-Host '[e2e] FAIL 服务端启动失败'
    exit 1
}

$code = 1
try {
    & dotnet run --project $Headless -- --scenario=all
    $code = $LASTEXITCODE
} finally {
    if (-not $KeepServer) {
        & powershell -NoProfile -ExecutionPolicy Bypass -File $StopPs1
    }
}

if ($code -eq 0) {
    Write-Host '[e2e] PASS'
} else {
    Write-Host ("[e2e] FAIL (headless exit " + $code + ")")
}
exit $code
