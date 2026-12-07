---
id: task-session-takeover-migration
type: task-spec
status: draft
title: 顶号（登录挤占）与玩家实体跨 hub 迁移
---

## Purpose

1. **顶号**：同一账号在新连接登录时，把玩家对象（没有则创建）绑定到新 gate，并踢掉旧连接。
2. **迁移**：把玩家实体从一个 hub 移到另一个 hub —— 老对象落地 Redis+Mongo，通知新服创建对象，
   新服创建后通知 gate 把该 entity 的消息接管到新 hub。

## Request（用户描述的目标流程）

- 顶号：新客户端经 EnterService → OnRequestService → 绑定 player（无则创建）到新 gate。
- 迁移：老对象数据落地 redis + mongodb → 通知新服务器创建对象 → 新服务器创建后通知 gate 接管
  entity 相关消息。

## Orient（代码现状，含一个断链）

### 登录 / 重连链路

- gate accept 时把登录请求推进 Redis list `cfg.EnterService`（`gate/MainClass.cs:522`）；
  客户端主动重连走 `Client.SendToServer(EnterService, …)` → 落到 `entity_{EnterService}_server_mq`
  （`gate/Clients.cs:51` + `ClientMsgHandle.cs:51`）。
- hub 侧 `GateMsgMqHandle` 有 `OnRequestService` / `OnReconnect` 事件，`MainClass.OnRequestService`
  会调 `service.EchoQueryServiceEntity(...)` 创建实体并 `clients.AddOrUpdate(userId, new Client(...))`。

### ⚠ 断链：EnterService 的队列没有人消费

- hub 的消费循环 `StartRedisMsg` 只 pop 两类 key：`hub_hub_{hubId}_mq` 和 `entity_{entityId}_server_mq`，
  而 entityId 来自 `_gateWaitQueue`；
- **`_gateWaitQueue` 从未被播种**（全仓库只有 3 处引用：声明、出队、回队），初始为空 →
  循环永远 `TryDequeue` 失败 → `entity_{EnterService}_server_mq` 与 `EnterService` 两个 list 都无人 pop →
  `OnRequestService` 在生产路径上**永远不会触发**。
- 结论：顶号 / 迁移要的入口（EnterService → OnRequestService）当前是断的，**必须先补播种**
  （启动时把本 hub 的服务队列名 enqueue 进 `_gateWaitQueue` 参与轮转），否则这两个功能没有落点。

### 可复用的现成机制

| 机制 | 位置 | 用途 |
|---|---|---|
| `clients.AddOrUpdate(userId, Client)` | `Service.EchoQueryServiceEntity` | 已经是「重绑到新 gate/conn」的语义，顶号可直接复用 |
| `HubKickOffClient{conn_id}` | gate `HubMsgHandle.OnHubKickOffClient` | hub→gate 踢指定连接；**hub 侧目前没有发送方**，需补 |
| 客户端收到 `KickOff` → `_kicked=true` 不再自动重连 | `client/Client.cs` | 顶号旧客户端不会重连死循环，已具备 |
| gate `cli.RegisterNetwork(entityId, network)` | `HubMsgHandle.OnHubCreatePlayerEntity` | **迁移接管的现成开关**：哪个 hub 的连接发来 CreatePlayerEntity/Refresh，gate 就把该 entity 指到哪个 hub |
| `hub_hub_{hubId}_mq` + `HubGlobalEvent` + `RegisterHubNotify/OnDoHubMsg` | 本轮刚修好 | hub→hub 通道；但**只路由到已登记实体**，迁移目标 hub 还没有实体，需要 hub 级命令 |
| `Player.Save()`（Mongo）+ 各子系统 Redis 权威 | `hub/Player.cs` | 迁移的「落地」一半已具备 |
| `Service.LoadOfflinePlayerAsync(userId)` 钩子 | friend 系统引入 | 迁移目标 hub「无连接建实体」可直接复用 |
| `_entities` 只增不删 | `MainClass.cs:298` | 迁移需要**移除**路径，当前没有 |

### 缺失、需要新增的东西

- 跨 hub 的**会话归属记录**（userId → hubId/gateName/connId/entityId/seq）：顶号要找到旧会话在哪个 hub，
  迁移要知道 gate 在哪；单 hub 内存里的 `clients` 字典跨 hub 看不见。
- hub 级（非实体级）命令分发：`hub_hub_{hubId}_mq` 循环里 `EntityId` 为空时当作 hub 命令。
- 实体的**销毁/摘除**路径（`_entities.TryRemove` + 从 `HubGlobalEvent` 注销 + 停掉旧 gate 指向）。
- 迁移期间的**围栏（fence）**：防止旧 hub 在移交后继续写 Mongo/Redis 造成回滚覆盖。

## Design（草案，待确认）

### 0. 前置修复（P0）

`StartRedisMsg` 启动时把本 hub 的服务队列名（`cfg.ServiceName`，与 gate 的 `EnterService` 同值）
enqueue 进 `_gateWaitQueue`，让它和实体队列一起轮转。补一条 ProtocolSmoke 断言：
登录请求推进 EnterService 后 `OnRequestService` 真的被调用。

### 1. 会话归属记录（顶号与迁移共用）

```
key:  session:{userId}            value: hubId|gateName|connId|entityId|seq   TTL 90s（hub 续期）
lock: session:lock:{userId}       RedisHandle.Lock（跨 hub 互斥，5s）
```

- 登录时持锁：读旧记录 → seq+1 写新记录 → 若旧记录 hubId≠本 hub 且 connId 不同 → 发顶号指令；
  同 hub 则本地直接踢。
- hub `TickClients` 里对在线玩家续期（和 `player_route` 的续期放一起）。
- 记录带 seq 是为了**防旧 hub 迟到写入**：任何「以某会话身份写数据」的操作可比对 seq（迁移围栏用它）。

### 2. 顶号流程

```
新客户端 → gate-B → EnterService 队列 → hub-2.OnRequestService
  ├─ 持 session:lock:{userId}
  ├─ 读 session:{userId} = (hub-1, gate-A, conn-1, entityId, seq=N)
  ├─ 写 session:{userId} = (hub-2, gate-B, conn-2, entityId, seq=N+1)
  ├─ 释放锁
  ├─ 若旧会话在别的 hub：hub_hub_{hub-1}_mq 发 HubSessionReplaced{entityId, seq=N+1, reason}
  │     旧 hub 的 player 实体（RegisterHubNotify）收到 →
  │       校验 seq 比自己大 → 向 _gates[gate-A] 发 HubKickOffClient{conn-1} → 本地标记 replaced、停止写
  │   若旧会话在本 hub：直接向 _gates[gate-A] 发 HubKickOffClient{conn-1}
  ├─ 复用或创建 player：
  │     _entities 里有该 userId 的活实体（同 hub）→ 复用，只重绑 clients[userId] + 重发 CreatePlayerEntity
  │     没有 → EchoQueryServiceEntity 正常创建
  └─ 新客户端收到 CreatePlayerEntity（新 conn），旧客户端收到 KickOff（不重连）
```

要点：
- **踢旧连接必须用旧 connId 定向**（`HubKickOffClient.conn_id`），不能走 `SendToGate(userId,…)` ——
  那一刻 `clients[userId]` 已经指向新 gate。
- 旧 hub 的 player 实体在踢完之后是否销毁？顶号语义下旧 hub 若不再持有会话，实体应进入「可回收」
  （保存一次 + 从 `_entities` 摘除），否则内存泄漏且双份实体可能双写。**这是需要确认的点**。

### 3. 迁移流程

```
触发（待定：admin 命令 / hub 排水 / 手动 API）指定 userId + targetHubId，在旧 hub-1 发起
  1. hub-1：player 进入 draining：新到的客户端请求回 "migrating"（或缓冲，待定）；
     调用 Player.Save()（Mongo）+ 确认各 Redis 子系统已落（它们本就 Redis 权威，无需额外动作）
  2. hub-1：hub_hub_{hub-2}_mq 发 HubMigrateRequest{userId, entityId, seq, fromHub}
     （hub 级命令：EntityId 字段留空、用新消息类型，避免被 HubGlobalEvent 当实体事件吞掉）
  3. hub-2：LoadOfflinePlayerAsync(userId) 从 Mongo 建实体（无 client）→
     登记进 _entities / HubGlobalEvent →
     CAS 抢 session:{userId}（seq+1，owner=hub-2）→
     向该玩家所在 gate（session 记录里的 gateName）发 CreatePlayerEntity/RefreshEntity
     → gate 用 hub-2 的连接重注册 cli.RegisterNetwork(entityId, hub2Network)  【接管完成】
     → 客户端本地已有同 entityId → 走 OnRefresh，零感知
  4. hub-2：hub_hub_{hub-1}_mq 回 HubMigrateResult{ok, seq}
  5. hub-1：收到 ok 且 seq 匹配 → 从 _entities / HubGlobalEvent 摘除实体、释放；
     收到 fail → 退出 draining，恢复服务
  围栏：hub-1 在发出 MigrateRequest 后记住 seq；任何后续写（Save/Redis）都比对 session seq，
        不匹配就放弃写，防止旧 hub 迟到覆盖新 hub 的数据。
```

要点：
- **entityId 保持不变**（建议）：客户端 `UpsertEntity` 对已存在的 entityId 走 `OnRefresh`，
  不需要删实体重建，重连/重同步逻辑也天然兼容。
- gate 接管不需要改 gate 代码：`OnHubCreatePlayerEntity` 已经按「消息来自哪条 hub 连接」重注册网络。
  唯一前提是 hub-2 与目标 gate 之间有 tcp 连接 —— hub 已通过 consul 连所有 gate，满足。
- 迁移与顶号共用 session 记录的 seq 做围栏，避免两套机制互相踩。

### 4. 新增协议 / 消息 / 钩子（清单）

- `hub_hub.proto`：`HubSessionReplaced{entity_id, seq, reason}`、
  `HubMigrateRequest{user_id, entity_id, seq, from_hub}`、`HubMigrateResult{user_id, seq, ok, code}`。
- `hub_gate.proto`：无新增（`HubKickOffClient` 已够用），但 hub 侧补发送 helper。
- `Consts`：3 个 hub 级方法名 + `client_kicked_reason`（可选，给客户端展示顶号文案）。
- `Service` 钩子：`OnSessionReplacedAsync(player, reason)`（游戏可做下线结算）、
  `OnEntityMigratedOut/In`（可选观测点）。
- `MainClass`：`_entities` 摘除路径、hub 级命令分发、EnterService 播种、session 续期。
- admin：`POST /api/player/migrate {userId, targetHub}`、`POST /api/player/kick {userId}`（顶号的手动形态）。

### 5. 测试计划（ProtocolSmoke 扩展）

- 顶号：同 hub 双连接登录 → 旧连接收到 KickOff 且不再自动重连；新连接拿到同一 entityId 的
  CreatePlayerEntity；旧 conn 的后续请求被拒/无响应而不影响新会话。
- 顶号跨 hub：harness 起两个 HubGlobalEvent/Service 实例模拟 hub-1/hub-2，验证 HubSessionReplaced
  路由与旧实体摘除。
- 迁移：hub-1 建实体并写若干状态 → 迁移到 hub-2 → 断言 hub-2 实体状态一致、gate 的 entity 网络
  指向 hub-2（用 harness 的 MiniGate 观察后续客户端请求落到哪个 hub）、hub-1 实体已摘除、
  旧 hub 迟到写被围栏挡住。

## 已确认的决策

1. **触发源**：不关心切换原因，只给接口（`MigrateAsync(userId, targetHubId)` + 可选的场景→hub 解析钩子）。
2. **entityId 保持不变**：客户端走 `OnRefresh`，零感知。
3. **在途请求：缓冲转发**（不丢、不报错；时序协议见下）。
4. **顶号后旧实体：保存一次后摘除**。
5. **EnterService 断链一并修**（P0）。

## 迁移的时序协议（缓冲转发，保序不丢）

关键约束：客户端请求在一条 WebSocket 上是有序的；gate 在 re-point 之前发给旧 hub、
之后发给新 hub。若新 hub 在旧 hub 转完缓冲前就开始直收，会乱序。所以 **gate re-point 放在最后**，
并用「墓碑静默期」收尾：

```
阶段 A  切割（旧 hub）
        _migrating = true：此后到达的客户端请求不执行，按到达序进 buffer
        向实体 actor 队尾投一个 fence job：它完成 = 切割前入队的所有 job 都跑完了
        （利用 actor 自身的串行性做干净切割，不需要额外锁）
阶段 B  落地（旧 hub）
        fence 完成 → Player.Save()（Mongo）；Redis 子系统本就权威，无需额外动作
        发 HubMigrateRequest{userId, entityId, seq, fromHub, buffer[]}
阶段 C  重建（新 hub）
        LoadOfflinePlayerAsync(userId) 从 Mongo 建实体（无 client）
        把 buffer[] 按序 replay 进 actor
        CAS 抢 session:{userId}（seq+1, owner=新 hub）
        回 HubMigrateResult{ok, seq}      ← 注意：此刻 gate 仍指向旧 hub
阶段 D  转尾（旧 hub）
        收到 ok 且 seq 匹配：把阶段 B 之后新攒的 buffer 以 HubMigrateForward 转给新 hub，
        然后给 entityId 立墓碑（T 秒内任何到达的该实体消息一律转发新 hub），摘除实体
        收到 fail：清 _migrating，把 buffer 本地执行，恢复服务
阶段 E  接管（新 hub）
        等旧 hub 报「墓碑静默」（grace 内无转发，默认 2s）→
        向玩家所在 gate 发 CreatePlayerEntity/Refresh（新 hub 连接）→
        gate 重注册 cli.RegisterNetwork(entityId, 新 hub 网络)   【接管完成】
        客户端本地同 entityId → OnRefresh
阶段 F  收尾
        旧 hub 墓碑到期删除；新 hub 触发 OnEntityMigratedIn 钩子
```

- **不丢**：切割后所有请求要么在 buffer、要么被墓碑转发；buffer 设上限（默认 512 条 / 5s），
  超限或迁移整体超时（默认 10s）→ 对缓冲项逐条回 error，客户端不挂死。
- **保序**：gate re-point 发生在「旧 hub 已无未转发消息」之后，全链路单一顺序源。
- **代价**：迁移窗口（约 grace + 传输，秒级）内客户端请求延迟变高但不失败。

## 对外接口面（触发无关）

```csharp
// ---- hub 侧：游戏 / 场景切换逻辑调用 ----
public Task<MigrationResult> MigrateAsync(string userId, string targetHubId,
    MigrateOptions? options = null);          // options: buffer 上限 / 超时 / grace

// ---- Service 钩子（游戏可选重写） ----
protected internal virtual string? ResolveTargetHub(Player player, string hint) => null;
    // 场景→hub 映射由游戏给；框架不猜
protected internal virtual Task OnEntityMigratingOutAsync(Player player, string targetHub) => Task.CompletedTask;
protected internal virtual Task OnEntityMigratedInAsync(Player player, string fromHub)  => Task.CompletedTask;
protected internal virtual Task OnSessionReplacedAsync(Player player, string reason)    => Task.CompletedTask;
    // 顶号时被挤掉的一方：做下线结算 / 提示

// ---- admin（手动形态，可选） ----
POST /api/player/migrate  { userId, targetHubId }
POST /api/player/kick     { userId, reason }     // 顶号的手动版
```

`MigrationResult`：`Ok / Code(migrated | already_migrating | target_unreachable | timeout |
buffer_overflow | not_found) / ElapsedMs`。

## Deferrals

- 自动负载均衡 / 热点 hub 自动疏散（只做接口 + 手动触发）。
- 迁移过程中的客户端无感断线重连优化（现有 resync 已够）。
- 跨 Redis 前缀（跨游戏）迁移。
