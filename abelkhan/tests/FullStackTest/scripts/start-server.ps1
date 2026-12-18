<#
用法：powershell -ExecutionPolicy Bypass -File scripts\start-server.ps1 [-NoBuild]

按顺序拉起多进程全栈测试的服务端：
  consul(dev, 8500) → redis(6380) → gate(9100 内网 / 9102 wss / 9103 health)
  → logic-1(hub, service=logic, 9201 health) → logic-2(hub, service=logic2, 9202 health)

两个 logic 节点共用 Redis；客户端用 ClientRequestService 的服务名（logic / logic2）定向到具体节点。

每个进程的工作目录放在 logs\<name>：core.Log 固定把 log.txt 写到 cwd，所以分开目录，
避免 gate 与 logic 抢同一个文件。gate 的 Pfx 路径按 cwd 写的是 ../../certs/gate.pfx。
#>
param(
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Root      = Split-Path -Parent $ScriptDir                      # abelkhan/tests/FullStackTest
$Repo      = (Resolve-Path (Join-Path $Root '..\..\..')).Path   # 仓库根
$ConfigDir = Join-Path $Root 'config'
$CertDir   = Join-Path $Root 'certs'
$LogDir    = Join-Path $Root 'logs'

$ConsulExe = Join-Path $Repo 'dependences\windows\consul\consul.exe'
$RedisExe  = Join-Path $Repo 'dependences\windows\redis\redis-server.exe'
$RedisConf = Join-Path $ConfigDir 'redis.conf'
$GateProj  = Join-Path $Repo 'abelkhan\gate\gate.csproj'
$GateDll   = Join-Path $Repo 'abelkhan\gate\bin\Debug\net10.0\gate.dll'
$LogicProj = Join-Path $Root 'Logic\Logic.csproj'
$LogicDll  = Join-Path $Root 'Logic\bin\Debug\net10.0\Logic.dll'

foreach ($exe in @($ConsulExe, $RedisExe, $RedisConf)) {
    if (-not (Test-Path $exe)) { throw "缺少依赖: $exe" }
}

if (-not $NoBuild) {
    Write-Host '[build] gate'
    & dotnet build $GateProj -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw 'gate 构建失败' }

    Write-Host '[build] logic'
    & dotnet build $LogicProj -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw 'logic 构建失败' }
}

if (-not (Test-Path $GateDll))  { throw "找不到 $GateDll（先构建 gate）" }
if (-not (Test-Path $LogicDll)) { throw "找不到 $LogicDll（先构建 logic）" }

# gate 的外部 WebSocket 端口用 UseHttps(pfx, password)：没有证书就生成一个自签的
$Pfx = Join-Path $CertDir 'gate.pfx'
if (-not (Test-Path $Pfx)) {
    New-Item -ItemType Directory -Force -Path $CertDir | Out-Null
    Write-Host '[cert] 生成自签证书 certs\gate.pfx（密码 fullstack）'
    & dotnet dev-certs https -ep $Pfx -p fullstack
    if (-not (Test-Path $Pfx)) { throw '生成 pfx 失败（先跑 dotnet dev-certs https 看报错）' }
}

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
foreach ($d in @('consul', 'redis', 'gate', 'logic-1', 'logic-2')) {
    New-Item -ItemType Directory -Force -Path (Join-Path $LogDir $d) | Out-Null
}

function Start-Component {
    param([string]$Name, [string]$FilePath, [string[]]$Arguments, [string]$WorkDir)

    $out = Join-Path $LogDir "$Name.out.log"
    $err = Join-Path $LogDir "$Name.err.log"
    $p = Start-Process -FilePath $FilePath -ArgumentList $Arguments -WorkingDirectory $WorkDir `
        -RedirectStandardOutput $out -RedirectStandardError $err -PassThru -WindowStyle Hidden
    Set-Content -Path (Join-Path $LogDir "$Name.pid") -Value $p.Id -Encoding ascii
    Write-Host ("[start] {0} pid={1}" -f $Name, $p.Id)
}

function Wait-Url {
    param([string]$Url, [int]$TimeoutSeconds = 30)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $r = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 2
            if ($r.StatusCode -eq 200) { return $true }
        } catch { }
        Start-Sleep -Milliseconds 300
    }

    return $false
}

function Wait-Tcp {
    param([string]$HostName, [int]$Port, [int]$TimeoutSeconds = 30)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $c = New-Object System.Net.Sockets.TcpClient
            $c.Connect($HostName, $Port)
            $c.Close()
            return $true
        } catch { }
        Start-Sleep -Milliseconds 300
    }

    return $false
}

try {

# 1) consul dev（内存模式，无需 data-dir）
Start-Component -Name 'consul' -FilePath $ConsulExe `
    -Arguments @('agent', '-dev', '-bind=127.0.0.1', '-client=127.0.0.1') `
    -WorkDir (Join-Path $LogDir 'consul')
if (-not (Wait-Url -Url 'http://127.0.0.1:8500/v1/status/leader' -TimeoutSeconds 30)) {
    throw 'consul 未就绪（看 logs\consul.out.log / logs\consul.err.log）'
}

# 2) redis（6380：避开本机其它测试/开发占用的 6379）
#    msys 版 redis-server 对 Windows 绝对路径处理有问题：cwd 切到 config 目录，传相对文件名
Start-Component -Name 'redis' -FilePath $RedisExe `
    -Arguments @('redis.conf') `
    -WorkDir $ConfigDir
if (-not (Wait-Tcp -HostName '127.0.0.1' -Port 6380 -TimeoutSeconds 15)) {
    throw 'redis 未就绪：看 logs/redis.out.log 与 logs/redis.err.log'
}

# 3) gate
Start-Component -Name 'gate' -FilePath 'dotnet' `
    -Arguments @($GateDll, (Join-Path $ConfigDir 'gate.json')) `
    -WorkDir (Join-Path $LogDir 'gate')
if (-not (Wait-Url -Url 'http://127.0.0.1:9103/health' -TimeoutSeconds 30)) {
    throw 'gate 未就绪（看 logs\gate\out.log / logs\gate.err.log）'
}

# 4) logic-1（hub 逻辑进程，HubId=logic-1，ServiceName=logic，health 9201）
Start-Component -Name 'logic-1' -FilePath 'dotnet' `
    -Arguments @($LogicDll, (Join-Path $ConfigDir 'hub.json')) `
    -WorkDir (Join-Path $LogDir 'logic-1')
if (-not (Wait-Url -Url 'http://127.0.0.1:9201/health' -TimeoutSeconds 30)) {
    throw 'logic-1 未就绪（看 logs\logic-1\out.log / logs\logic-1.err.log）'
}

# 5) logic-2（第二个 hub 逻辑进程，HubId=logic-2，ServiceName=logic2，health 9202）
Start-Component -Name 'logic-2' -FilePath 'dotnet' `
    -Arguments @($LogicDll, (Join-Path $ConfigDir 'hub2.json')) `
    -WorkDir (Join-Path $LogDir 'logic-2')
if (-not (Wait-Url -Url 'http://127.0.0.1:9202/health' -TimeoutSeconds 30)) {
    throw 'logic-2 未就绪（看 logs\logic-2\out.log / logs\logic-2.err.log）'
}

# hub 通过 consul 发现 gate 才会回连 gate 的内网口；等 consul 健康检查把三个服务标成 passing
Write-Host '[wait] 等 consul 健康检查通过（gate / logic / logic2）'
$deadline = (Get-Date).AddSeconds(40)
$passing = $false
while ((Get-Date) -lt $deadline) {
    try {
        $g = @((Invoke-WebRequest -Uri 'http://127.0.0.1:8500/v1/health/service/gate?passing' -UseBasicParsing -TimeoutSec 2).Content | ConvertFrom-Json)
        $l1 = @((Invoke-WebRequest -Uri 'http://127.0.0.1:8500/v1/health/service/logic?passing' -UseBasicParsing -TimeoutSec 2).Content | ConvertFrom-Json)
        $l2 = @((Invoke-WebRequest -Uri 'http://127.0.0.1:8500/v1/health/service/logic2?passing' -UseBasicParsing -TimeoutSec 2).Content | ConvertFrom-Json)
        if ($g.Count -gt 0 -and $l1.Count -gt 0 -and $l2.Count -gt 0) { $passing = $true; break }
    } catch { }
    Start-Sleep -Milliseconds 500
}

if (-not $passing) {
    Write-Host '[warn] consul 健康检查 40s 内还没把 gate/logic/logic2 标成 passing，查看 logs\ 下的输出'
}

# 等两个 hub 都回连上 gate 的内网口（9100 出现两条 ESTABLISHED）：没连上之前客户端登录会因
# SendToGate gate-1 not found 把 CreatePlayerEntity 丢掉
Write-Host '[wait] 等 logic-1 / logic-2 连上 gate 内网口 9100'
$deadline = (Get-Date).AddSeconds(25)
$connected = $false
while ((Get-Date) -lt $deadline) {
    $est = @(& netstat -ano | Select-String -Pattern ':9100\s+127\.0\.0\.1:\d+\s+ESTABLISHED')
    if ($est.Count -ge 2) {
        $connected = $true
        break
    }
    Start-Sleep -Milliseconds 300
}
if (-not $connected) {
    Write-Host '[warn] logic-1 / logic-2 还没都连上 gate 内网口 9100（看 logs\logic-1\log.txt、logs\logic-2\log.txt）'
}

} catch {
    Write-Host "[error] $($_.Exception.Message)"
    & (Join-Path $ScriptDir 'stop-server.ps1')
    exit 1
}

Write-Host ''
Write-Host '服务端已启动:'
Write-Host '  consul  http://127.0.0.1:8500'
Write-Host '  redis   127.0.0.1:6380'
Write-Host '  gate    wss://127.0.0.1:9102/  (内网 9100 / health 9103)'
Write-Host '  logic-1 hub 逻辑进程 service=logic  (health 9201)'
Write-Host '  logic-2 hub 逻辑进程 service=logic2 (health 9202)'
Write-Host '日志: logs\<name>\log.txt 与 logs\<name>.out.log / logs\<name>.err.log'
Write-Host '停止: powershell -ExecutionPolicy Bypass -File scripts\stop-server.ps1'
Write-Host '端到端测试: powershell -ExecutionPolicy Bypass -File scripts\run-e2e.ps1'
