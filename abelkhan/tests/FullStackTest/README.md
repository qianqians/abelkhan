# 全栈多进程测试工程（服务端 logic）

真实拉起 **consul + redis + gate + logic(hub)** 四个进程的集成测试工程：
客户端经 WebSocket(wss) 连 gate，gate 把登录请求投给 hub 逻辑进程，hub 负责玩家实体与框架全部业务协议
（背包 / 邮件 / 商城 / 排行榜 / 好友 / 聊天 / 帮会 / 任务）。

> 客户端逻辑在 `stride/` 目录下的工程里（后续任务），本目录是**服务端**部分。

```
FullStackTest/
├── Logic/                      # logic 进程（Exe，程序集 Logic）
│   ├── Program.cs              # 读 HubConfig → RegisterService("logic", GameService) → RunMain(args)
│   ├── GameService.cs          # hub.Service 实现：登录 argv=userId、展示信息、示例目录、钩子
│   └── GamePlayer.cs           # hub.Player 实现：FullInfo/ClientInfo/Save（内存快照，不依赖 Mongo）
├── config/
│   ├── gate.json               # GateConfig（wss 9102 / 内网 9100 / health 9103）
│   ├── hub.json                # HubConfig（ServiceName=logic，health 9201）
│   └── redis.conf              # 测试用最小 redis 配置（端口 6380，避开本机其它 Redis）
├── scripts/
│   ├── start-server.ps1        # 构建 → 生成 pfx → 起 consul/redis/gate/logic → 等健康
│   └── stop-server.ps1         # 按 logs\*.pid 停进程
├── certs/                      # 运行时生成 gate.pfx（自签，密码 fullstack）
└── logs/                       # 各进程日志（运行时生成）
```

## 1. 架构与端口

| 进程 | 地址 | 说明 |
|---|---|---|
| consul | http://127.0.0.1:8500 | `consul agent -dev`；gate/logic 都注册到它 |
| redis | 127.0.0.1:6380 | 各子系统存储 + gate↔hub 的 `entity_{serviceName}_server_mq` 队列 |
| gate | 内网 TCP 9100 / **wss 9102** / health 9103 | 外部 WS 接入（自签证书 `certs/gate.pfx`） |
| logic(hub) | health 9201 | `HubConfig.ServiceName = "logic"`，与 gate 的 `EnterService` 一致 |

链路：`客户端 --wss--> gate --(consul 发现后 hub 回连 gate 内网口 / Redis mq)--> logic(hub)`

- gate 注册 Consul 服务 `gate`（ID=`GateId`，Port=内网口 +健康检查 `/health`）；
  hub 的 `ConsulServiceWatcher` 发现 `gate` 后回连它的内网口。
- gate 在 WS accept 时会往 `entity_logic_server_mq` 推一条 `GateForwardClientRequestService{ServiceName="logic"...}`，
  hub 的 `StartRedisMsg` 按已注册的服务名轮询这个队列 → `MainClass.OnRequestService` →
  `SessionCoordinator.OnLoginAsync`。

## 2. 启动 / 停止（Windows PowerShell）

```powershell
# 在仓库根目录
powershell -ExecutionPolicy Bypass -File abelkhan\tests\FullStackTest\scripts\start-server.ps1
# 停
powershell -ExecutionPolicy Bypass -File abelkhan\tests\FullStackTest\scripts\stop-server.ps1
```

脚本会：构建 `gate` 与 `Logic` → 没有证书时用 `dotnet dev-certs https -ep certs\gate.pfx -p fullstack` 生成 →
依次起 consul / redis(6380) / gate / logic → 等 `/health` 与 consul 健康检查通过。

日志：`logs\<name>\log.txt`（core.Log，固定写 cwd）与 `logs\<name>.out.log` / `.err.log`。

## 3. 登录约定（服务端）

- 登录参数 `argv` = **UTF-8 的 userId 字符串**。
- 客户端配置：`ServiceName = "logic"`（或重连时 `UserId = <userId>`），连接后发
  `ClientRequestService("logic", argv)` / `ClientRequestReconnect(userId, argv)`。
- gate accept 自动推的那条 **空 argv** `GateForwardClientRequestService` 被 `GameService`
  忽略（`EchoQueryServiceEntity` 返回 null），不建占位实体。
- 登录成功 → `CreatePlayerEntity{EntityId="player-"+userId, EntityType="player", Argv=ClientInfo BSON}`；
  `ClientInfo` 字段：`UserId` / `Nickname` / `Level`。
- 断线重连：`ClientRequestReconnect` 走 `SessionCoordinator.OnLoginAsync`（活着的玩家 `RebindAsync`
  重发 `CreatePlayerEntity`，不在本 hub 的按 argv 重建）。
- 存档：测试工程不接 Mongo，`GamePlayer.Save()` 写进程内快照 `GameService.Snapshots`。

## 4. 示例内容

- 物品目录：`gold` / `diamond` / `potion`（`potion` 可用 `使用背包物品` 协议消耗）。
- 任务目录：`q1 新人试炼`（自动接取；进度条件 `chat|world >= 1`）。
- 帮会任务目录：`guild-daily 帮会日常`（`hub.json` 的 `Guild.DefaultTaskIds` 会自动发布）。
- 展示信息解析（聊天 / 好友 / 帮会 / 排行榜）：用快照里的 `Nickname`（默认=userId）。
- 邮件条件：`(Level, 0)`。

## 5. 备注

- 三个 Redis key 前缀（`Shop` / `Leaderboard` / `Friend` / `Chat` / `Guild` / `Quest`）统一用 `fullstack:`；
  gate 的 `Friend.KeyPrefix` / `PresenceTtlMs` 必须与 hub 的 `Friend` 一致。
- 每个进程 cwd 分开到 `logs\<name>`，所以 `config/gate.json` 里的 `Pfx` 写的是 `../../certs/gate.pfx`
  （相对 gate 进程的 cwd = `logs/gate`）。手动直接跑 gate 时注意 cwd 或改成绝对路径。
- 环境需要 Windows 版 consul/redis（`dependences/windows/`）。
