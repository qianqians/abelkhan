# 全栈多进程测试工程（服务端 logic）

真实拉起 **consul + redis + gate + logic-1 + logic-2** 的集成测试工程：
客户端经 WebSocket(wss) 连 gate，gate 把登录请求投给 hub 逻辑进程，hub 负责玩家实体与框架全部业务协议
（背包 / 邮件 / 商城 / 排行榜 / 好友 / 聊天 / 帮会 / 任务）。

> 客户端逻辑在 `stride/` 目录下的工程里（`Abelkhan.Stride.Client` / `.Game` / `.Headless`），
> 本目录是**服务端**部分。多节点顶号 / 迁移的端到端测试由 `scripts/run-e2e.ps1` 驱动
> `stride/Abelkhan.Stride.Headless --scenario=all` 跑。

```
FullStackTest/
├── Logic/                      # logic 进程（Exe，程序集 Logic）
│   ├── Program.cs              # 读 HubConfig → RegisterService(ServiceName, GameService) → RunMain(args)
│   ├── GameService.cs          # hub.Service 实现：登录 argv=userId、Redis 读档、展示信息、示例目录、钩子
│   └── GamePlayer.cs           # hub.Player 实现：FullInfo/ClientInfo/Save（写 Redis）+ 测试后台协议
├── config/
│   ├── gate.json               # GateConfig（EnterService=logic，wss 9102 / 内网 9100 / health 9103）
│   ├── hub.json                # logic-1：HubId=logic-1，ServiceName=logic，health 9201
│   ├── hub2.json               # logic-2：HubId=logic-2，ServiceName=logic2，health 9202
│   └── redis.conf              # 测试用最小 redis 配置（端口 6380，避开本机其它 Redis）
├── scripts/
│   ├── start-server.ps1        # 构建 → 生成 pfx → 起 consul/redis/gate/logic-1/logic-2 → 等健康
│   ├── stop-server.ps1         # 按 logs\*.pid 停进程
│   └── run-e2e.ps1             # 起服 → stride headless --scenario=all → 停服（退出码=测试结果）
├── certs/                      # 运行时生成 gate.pfx（自签，密码 fullstack）
└── logs/                       # 各进程日志（运行时生成；每个进程独立 cwd）
```

## 1. 架构与端口

| 进程 | 地址 | 说明 |
|---|---|---|
| consul | http://127.0.0.1:8500 | `consul agent -dev`；gate / logic / logic2 都注册到它 |
| redis | 127.0.0.1:6380 | 各子系统存储 + 玩家存档 + gate↔hub 的 `entity_{serviceName}_server_mq` 队列 |
| gate | 内网 TCP 9100 / **wss 9102** / health 9103 | 外部 WS 接入（自签证书 `certs/gate.pfx`）；accept 推 `EnterService=logic` |
| logic-1 (hub) | health 9201 | `HubId=logic-1`，`ServiceName=logic`（登录队列 `entity_logic_server_mq`） |
| logic-2 (hub) | health 9202 | `HubId=logic-2`，`ServiceName=logic2`（登录队列 `entity_logic2_server_mq`） |

链路：`客户端 --wss--> gate --(consul 发现后 hub 回连 gate 内网口 / Redis mq)--> logic(hub)`

- gate 注册 Consul 服务 `gate`（ID=`GateId`，Port=内网口 + 健康检查 `/health`）；
  两个 hub 都通过 `ConsulServiceWatcher` 发现 `gate` 并回连它的内网口（9100 两条 ESTABLISHED）。
- 客户端用 `ClientRequestService(serviceName, argv)` 里的**服务名定向到节点**：
  `logic` → logic-1，`logic2` → logic-2（gate 把 `GateForwardClientRequestService` 推入
  `entity_{serviceName}_server_mq`，各 hub 按自己注册的服务名轮询）。
  gate accept 时自动推的那条服务名是 `EnterService="logic"` 的**空 argv** 请求会被 `GameService`
  忽略（`EchoQueryServiceEntity` 返回 null），不会建占位实体。
- 两个 hub 共用同一个 Redis 与 gate；顶号 / 迁移时通过 `hub_hub_{hubId}_mq` 发跨节点命令
  （`HubSessionReplaced` / `HubMigrateRequest` / `HubMigrateForward` / `HubMigrateQuiet` / `HubMigrateResult`）。

## 2. 启动 / 停止 / 一键端到端

```powershell
# 在仓库根目录
powershell -ExecutionPolicy Bypass -File abelkhan\tests\FullStackTest\scripts\start-server.ps1
powershell -ExecutionPolicy Bypass -File abelkhan\tests\FullStackTest\scripts\stop-server.ps1

# 一键端到端（起服 → stride/Abelkhan.Stride.Headless --scenario=all → 停服；退出码 0 = 全过）
powershell -ExecutionPolicy Bypass -File abelkhan\tests\FullStackTest\scripts\run-e2e.ps1
# 保留服务端（方便看日志）：
powershell -ExecutionPolicy Bypass -File abelkhan\tests\FullStackTest\scripts\run-e2e.ps1 -KeepServer
```

`start-server.ps1` 会：构建 `gate` 与 `Logic` → 没有证书时用
`dotnet dev-certs https -ep certs\gate.pfx -p fullstack` 生成 → 依次起
consul / redis(6380) / gate / logic-1 / logic-2 → 等 9201+9202 `/health`、consul 中
`gate/logic/logic2` passing、9100 出现两条 ESTABLISHED。

日志：`logs\<name>\log.txt`（core.Log，固定写 cwd）与 `logs\<name>.out.log` / `.err.log`
（`logic-1`、`logic-2` 各一份）。

## 3. 登录约定与存档

- 登录参数 `argv` = **UTF-8 的 userId 字符串**。
- 首连：`ClientRequestService("logic" | "logic2", argv)`；重连：`ClientRequestReconnect(userId, argv)`。
- 登录成功 → `CreatePlayerEntity{EntityId="player-"+userId, EntityType="player", Argv=ClientInfo BSON}`；
  `ClientInfo` 字段：`UserId` / `Nickname` / `Level`。
- 断线 / 顶号重连：`ClientRequestReconnect` 走 `SessionCoordinator.OnLoginAsync`（活着的玩家
  `RebindAsync` 重发 `CreatePlayerEntity`，不在本 hub 的按 argv 新建）。
- 存档：测试工程不接 Mongo，`GamePlayer.Save()` **同步**写 Redis 字符串
  `fullstack:player:{userId}`（BSON → JSON）；`CreateEntity` / `LoadOfflinePlayerAsync` 从它读档，
  所以跨 hub 顶号与迁移重建拿到同一份存档（等级等字段随实体走）。同步写是为了避免
  「Save 后立刻发 `HubMigrateRequest`，新 hub 还没读到档案」的竞态。

## 4. 测试后台协议（`proto/fullstack_test.proto`）

只在测试 logic 的 `GamePlayer` 里注册 handler（新登录与迁移重建的实体都会挂）：

| 方法 | 请求 / 回包 | 用途 |
|---|---|---|
| `fullstack_test_who_am_i` | `TestAdminWhoAmI` → `TestAdminWhoAmIResult` | 查当前实体所在 `hub_id` / `entity_id` / `user_id` / `nickname` / `level` |
| `fullstack_test_set_level` | `TestAdminSetLevel{level}` → `TestAdminSetLevelResult` | 改 `Level` 并立刻 `Save()` 到 Redis（验证存档随实体迁移） |
| `fullstack_test_migrate` | `TestAdminMigrate{target_hub_id}` → `TestAdminMigrateResult` | 触发把本实体迁到目标 hub：排到当前请求处理完后的 actor job 里再 `Task.Run(() => MainClass.MigrateAsync(...))`（不能在当前 job 里 await，否则 `MigrateAsync` 内部的 fence job 永远排不到 → `fence_timeout`） |

## 5. 示例内容

- 物品目录：`gold` / `diamond` / `potion`（`potion` 可用 `使用背包物品` 协议消耗）。
- 任务目录：`q1 新人试炼`（自动接取；进度条件 `chat|world >= 1`）。
- 帮会任务目录：`guild-daily 帮会日常`（`Guild.DefaultTaskIds` 会自动发布）。
- 展示信息解析（聊天 / 好友 / 帮会 / 排行榜）：昵称直接用 userId。
- 邮件条件：`(Level, 0)`。

## 6. 备注

- 各子系统 Redis key 前缀（`Shop` / `Leaderboard` / `Friend` / `Chat` / `Guild` / `Quest`）统一 `fullstack:`；
  两个 hub 与 gate 的 `Friend.KeyPrefix` / `PresenceTtlMs` 必须一致。
- 每个进程 cwd 分开到 `logs\<name>`，所以 `config/gate.json` 里的 `Pfx` 写的是 `../../certs/gate.pfx`
  （相对 gate 进程的 cwd = `logs/gate`）。手动直接跑 gate 时注意 cwd 或改成绝对路径。
- 环境需要 Windows 版 consul/redis（`dependences/windows/`）。
