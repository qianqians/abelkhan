---
id: task-fullstack-testserver
type: task-spec
status: draft
title: 多进程全栈测试工程（服务端 logic + stride 客户端）
---

## Request

生成一个可端到端运行的测试工程：真实拉起 consul + redis + gate + logic(hub) 多进程，
客户端经 WebSocket 连服务器；客户端逻辑放在 `stride/` 目录下的工程里。
本次先做**服务器的逻辑**。

## Orient（代码现状）

- `hub` 是类库：有 `MainClass.RunMain(args)`（读 args[0] 的 `HubConfig` JSON），但无
  `Program.Main`、无具体 `Service`/`Player` 子类，`RegisterService` 从未被调用。
- `hub.Service` 需要 `ConcurrentDictionary<string, Client> clients`；`hub.Player` 还需要
  `redis`/`clients`/`gates`。`MainClass` 的 `_clients/_gates/_entities/_redis` 都是 private，
  游戏逻辑无法构造共享这些实例的 Service/Player。
- `gate` 是可执行程序（`GateConfig` JSON，`args[0]`）。`PortExternal` 用
  `listenOptions.UseHttps(pfx, password)` → 必须给 pfx；`PortInternal` 是 hub 回连的 TCP 口。
  gate 在 Consul 注册服务 `gate`（ID=GateId，Port=PortInternal），健康检查 `http://Ip:PortHealth/health`。
- gate 在 WS accept 时：下发 `NotifyConnID`，并向 Redis list `entity_{EnterService}_server_mq`
  推一条 **空 argv** 的 `GateForwardClientRequestService`。
- 客户端 `Client.EnterServer()`：`UserId` 非空 → `ClientRequestReconnect(userId, argv)`；
  否则 `ClientConfig.ServiceName` 非空 → `ClientRequestService(serviceName, argv)`。
- hub 的 `OnRequestService` → `SessionCoordinator.OnLoginAsync(service, gateName, connId, data)`：
  `PeekLoginUserId(data)` 命中活玩家就复用（顶号），否则 `EchoQueryServiceEntity` 新建。
- hub 的 `MainClass.OnReconnect(userId, gateName, connId)` 目前只更新 `_clients`：
  不重建/重绑实体，也不重发 `CreatePlayerEntity`（真实 gate 的重连是断的）。
- 环境：`dependences/windows/consul/consul.exe`、`dependences/windows/redis/redis-server.exe`；
  无 mongod；sandbox 无显示会话（Stride 客户端后做）。
- 配置样例只有 `abelkhan/admin/config.example.json`；gate/hub 没有。

## Product（推断，待确认）

- 一个测试工程目录：服务端 logic 可执行进程 + gate/hub 配置 + 启停脚本；客户端在 `stride/`。
- 登录身份：客户端 `ClientRequestService`/`ClientRequestReconnect` 的 `argv` = UTF-8 的 userId。
  gate accept 自动推的那条空 argv 请求不创建实体（直接忽略）。
- 玩家数据：测试工程不依赖 Mongo，进程内快照（`Save()` 覆写），可支持迁移读档钩子。
- 框架自带的背包/邮件/商城/排行榜/好友/聊天/帮会/任务协议自动可用；示例目录里放少量条目。

## Design

### 1. hub 框架补齐（最小改动）

- `hub.MainClass` 增加只读属性：`Clients`、`Gates`、`Entities`、`Redis`（游戏逻辑构造
  Service/Player 时的共享句柄）。
- 真实 gate 的 `ClientRequestReconnect` 走会话层：
  - `GateMsgMqHandle.OnReconnect` 事件带上 `argv`（`byte[]`）；
  - `MainClass.OnReconnect(userId, gateName, connId, argv)` 选服务后调
    `SessionCoordinator.OnLoginAsync(service, gateName, connId, argv, userIdOverride: userId)`；
  - `SessionCoordinator.OnLoginAsync/LoginOrReuseAsync` 增加可选 `userIdOverride`：
    活玩家 → `RebindAsync`（重发 CreatePlayerEntity）；不在 → `EchoQueryServiceEntity(argv)`。
- 不改协议、不改 gate。

### 2. 测试工程服务端：`abelkhan/tests/FullStackTest/`

```
Logic/Logic.csproj        # Exe，namespace FullStackTest.Logic，AssemblyName Logic
  Program.cs              # 读 HubConfig 取 ServiceName；new MainClass(); RegisterService; RunMain(args)
  GameService.cs          # : hub.Service —— CreateEntity / PeekUserId / 忽略空 argv 登录 /
                          #   展示信息解析 / 邮件条件 / 示例 Item/Quest/GuildTask 目录 / LoadOfflinePlayerAsync
  GamePlayer.cs           # : hub.Player —— FullInfo/ClientInfo/Save（内存快照）
config/gate.json          # GateConfig
config/hub.json           # HubConfig（HubId=logic-1, ServiceName=logic）
scripts/start-server.ps1  # 构建→生成 pfx→起 consul/redis/gate/logic→等健康
scripts/stop-server.ps1   # 按 pid 停进程
README.md
```

- 登录 argv = UTF-8 userId；`CreateEntity` 的 `entityId = "player-" + userId`。
- 逻辑在 `EchoQueryServiceEntity` 里对 `info.Length == 0` 返回 null（`SessionCoordinator`
  已能处理 null → 跳过），从而忽略 gate accept 空 argv 推送。
- 端口：consul 8500，redis 6379，gate internal 9100 / external(wss) 9102 / health 9103，
  logic health 9201。
- 各进程 cwd 分开（`logs/<name>`），避免 `Log` 的 `log.txt` 同文件争用；gate 的 Pfx 用
  `../../certs/gate.pfx`（相对 cwd）。证书由脚本用 `dotnet dev-certs https -ep ... -p ...` 生成。
- Redis key 前缀统一 `fullstack:`（gate.Friend 与 hub.Friend 必须一致）。

### 3. 客户端（stride 侧）

```
stride/Abelkhan.Stride.Client/     # 引擎无关客户端逻辑（net10.0 类库，引用 client + MongoDB.Bson）
  AbelkhanClientOptions.cs         # 默认 Wss=wss://127.0.0.1:9102/、ServiceName=logic、UserId=u1；LoginArgv=UTF8(UserId)
  GamePlayer.cs                    # client.Player 子类：OnCreate/OnRefresh 解析 ClientInfo BSON（UserId/Nickname/Level），通知转事件/日志
  GameClientService.cs             # client.Service：CreatePlayerEntity → GamePlayer（创建时解析完 argv 才触发 Created）
  AbelkhanGameClient.cs            # 封装 client.Client：Connect(reconnect)、WaitPlayer、AfterLoginAsync、ChatRoundTripAsync、SendChat/SendPrivate
  AbelkhanClientCli.cs             # 命令行/环境变量（--wss/--service/--user/--channel/--autochat 或 ABELKHAN_*）
stride/Abelkhan.Stride.Game/       # Stride 接入层（GameSystem + MainThreadDispatcher 主线程桥），复用 Client 库
stride/Abelkhan.Stride.Windows/    # Stride Windows 启动器（默认指向 FullStackTest 服务端）
stride/Abelkhan.Stride.Headless/   # 无显示环境（CI/沙箱）跑同一套客户端逻辑：login→smoke→reconnect→smoke，失败退出码非 0
```

登录约定：首连 `ClientConfig.ServiceName="logic"`、`Argv=UTF8(userId)`、`ClientConfig.UserId` 留空 →
`ClientRequestService`；`GamePlayer.OnCreate` 从 `ClientInfo` BSON 解出 `UserId` 写到 `Player.UserId`，
断线自动重连时 `EnterServer` 自动用 `Player.UserId` 发 `ClientRequestReconnect(userId, argv)`。
`ConnectAsync(reconnect: true)` 则直接用 `ClientConfig.UserId=options.UserId` 发 `ClientRequestReconnect`（验证重连接回）。

## Unconfirmed assumptions

- 工程位置/命名 `abelkhan/tests/FullStackTest` 与 service 名 `logic` 未经用户确认。
- 不接 Mongo（环境无 mongod）：玩家存档走进程内快照。
- 真实 gate 重连（`ClientRequestReconnect`）通过 `userIdOverride` 修复，仅本测试工程需要。

## Deferrals

- stride 侧客户端逻辑与端到端自动化断言，后续任务。
- 多 logic 节点 / 顶号 / 迁移的端到端脚本。

### 4. 多 logic 节点：顶号 / 迁移端到端测试

- 两个 logic 进程：`logic-1`（`config/hub.json`，HubId=logic-1，ServiceName=`logic`，health 9201）与
  `logic-2`（`config/hub2.json`，HubId=logic-2，ServiceName=`logic2`，health 9202）。
  客户端用 `ClientRequestService(serviceName)` 里的服务名定向到具体节点（gate 的 `EnterService`
  仍是 `logic`，accept 自动推的空 argv 请求只到 hub-1 并被忽略）。两节点共用同一 Redis（6380）。
- 存档改存 Redis（`fullstack:player:{userId}`，BSON → JSON 字符串）：`GamePlayer.Save()` 同步写
  （迁移在 `Save()` 之后立刻向新 hub 发请求，必须写完才返回），`CreateEntity` / `LoadOfflinePlayerAsync`
  从 Redis 读档；这样跨 hub 登录/迁移读得到同一份存档。
- 测试协议 `proto/fullstack_test.proto`（只在测试 logic 注册 handler）：
  - `test_admin_who_am_i` → hub_id / entity_id / user_id / nickname / level
  - `test_admin_set_level` → 改 level 并 `Save()`（验证迁移时存档跟着实体走）
  - `test_admin_migrate{target_hub_id}` → 排到当前请求处理完后的 actor job 里再 `Task.Run`
    调 `MainClass.MigrateAsync(userId, target)`（不能在当前 job 里 await，否则迁移内的 fence job 被堵死）；
    客户端随后等 `GamePlayer.Refreshed`（gate re-point 时重发的 `CreatePlayerEntity`）并轮询 WhoAmI。
- 客户端（`stride`）：`AbelkhanGameClient` 加 `WhoAmIAsync` / `SetLevelAsync` / `MigrateAsync`；
  `Abelkhan.Stride.Headless --scenario=smoke|takeover-same|takeover-cross|migrate|all`：
  - `takeover-same`：同一用户两次登录都在 hub-1 → 旧客户端收到 KickOff，新客户端同一实体可用；
  - `takeover-cross`：hub-1 登录 → hub-2 登录 → 旧客户端被踢（`HubSessionReplaced`），新客户端读到 Redis 存档；
  - `migrate`：hub-1 登录 → set_level → migrate 到 logic-2 → 等 Refreshed → WhoAmI 显示 logic-2 且 level 保持 → 发言广播正常。
- `scripts/start-server.ps1` 起两个 logic 并等 9201/9202 健康、consul 中 `logic`/`logic2` passing、
  9100 两条 ESTABLISHED；`scripts/run-e2e.ps1` 起服 → headless `--scenario=all` → 停服并回传退出码。
