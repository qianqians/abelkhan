---
id: task-friend-system
type: task-spec
status: draft
title: 好友系统（离线申请 / 临时占位 / 跨服确认 / 上限可扩展）
---

## Purpose

在 hub 侧新增好友系统，按「申请 → 离线消息 → 同意占位 → 跨服确认 → 回执」的流程实现添加好友，
好友数有上限（全局默认 + 每玩家可扩展），支持删除好友，并在上下线时给在线好友推送事件。

## Request（用户描述的加好友流程）

```
B 请求添加 A 为好友
  → 发送离线消息到 A（此处判断 A 的好友数是否已达上限）
  → A 上线（通知 A 处理添加好友事件）
  → A 同意
      → 在 A 的存档中临时标记「预计添加的好友数」（占位）
      → 发送确认加好友的消息到 B 所在的服务器
          （B 不在线时从数据库拉取数据并创建 B 实例）
          → 判断 B 好友数在上限内 → 添加好友 A
      → 返回确认消息到 A（清除 A 的临时标记，并更新好友列表）
```

其余需求：

1. 好友数有上限，上限可以扩展。
2. 添加好友不可超出上限。
3. 玩家上线推送上线事件给好友（下线同样推送）。
4. 玩家可以删除好友。

## Orient（代码现状与缺口）

- Redis：`RedisHandle` 已封装 `Execute`、set 原语、`Lock/UnLock`（用户级锁现成可用）。
- 上线：hub `MainClass.OnRequestService → Service.EchoQueryServiceEntity` 创建玩家实体。
- 下线：**gate 是连接权威**（收心跳、`TickClients` 3s 剔除 >10s 无心跳的连接）。hub 的
  `Client.LastEventTime` 只在属性 getter 时刷新、无心跳喂入，**不能**用于下线判定。
- 跨服推消息：`BaseEntity.NotifyListMq` → `entity_{userId}_client_mq` 由 gate 投递；**没有 hub↔hub 通道**
  （`hub_hub.proto` 只有一个未使用的 `TakeOverUser`；`ConsulServiceWatcher` 只监听 gate/db_proxy）。
- **没有离线实例创建路径**：`EchoQueryServiceEntity` 只从客户端连接建实体；离线加载需用 `MongoProxy.Find`。
- 在线状态：只有 gate 上报的总数，没有 per-user 标记（需新增 presence）。

## Product（已确认）

- **关系模型**：好友申请 + 同意 / 拒绝，双向关系。
- **上限**：`生效上限 = FriendSettings.MaxFriends(全局默认) + extra:{userId}(每玩家额外位)`；
  `extra` 由游戏发放（VIP / 道具 / 等级），改数据即扩展，不改代码。
- **离线消息**：申请以 `inbox` set 为离线载体，A 上线时拉取并收到处理提示。
- **临时占位**：A 同意后先占位（存档 `PendingFriendReserve` + Redis 权威计数），B 确认后清除；
  超时自动回滚，防止 hub 崩溃导致好友位永久泄漏。
- **在线事件**：上线 + 下线都推给在线好友；好友列表带每人在线状态。
- **权威存储**：Redis（原子双写）为权威；玩家存档（MongoDB）保存镜像 + 临时占位标记。
- **跨服通道**：Redis hub 指令队列 `hub:{hubId}:mq` + `player_route:{userId}` 路由。
- **离线实例**：创建时持用户级 Redis 锁，与登录路径互斥。

## Design

### 1. Redis 结构

所有好友 key 共用 `{friend}` hash tag，跨 key Lua 安全（Cluster 下同 slot）。

| Key | 类型 | 说明 |
|---|---|---|
| `friend:{friend}:{uid}` | set | **好友列表（权威）** |
| `friend:{friend}:inbox:{uid}` | set | 收到的待处理申请 = 离线消息载体 |
| `friend:{friend}:sent:{uid}` | set | 已发出的待处理申请 |
| `friend:{friend}:extra:{uid}` | string | 个人额外好友位（默认 0） |
| `friend:{friend}:reserved:{uid}` | string | **临时占位计数**（同意后 +1，确认/回滚后 -1） |
| `friend:{friend}:pending:{uid}` | zset | 占位明细 `member = 对方id`，`score = 占位截止 tick`（超时回收用） |
| `presence:{uid}` | string | 在线标记 = gateId（TTL 15s，gate 维护） |
| `player_route:{uid}` | string | 玩家所在 hubId（TTL 60s，hub 维持） |
| `hub:{hubId}:mq` | list | 跨 hub 指令队列（每个 hub 消费自己的） |

`FriendSettings`：`KeyPrefix`、`MaxFriends`（默认 50）、`MaxPendingRequests`（收件箱上限，防骚扰）、
`ReserveTimeoutMs`（占位超时，默认 30s）。

### 2. 上限与占位（核心方案）

- 有效占用 = `SCARD(friend:{uid}) + reserved:{uid}`，上限 = `MaxFriends + extra:{uid}`。
- 占位是**权威计数**（Redis），存档里的 `PendingFriendReserve` 只是镜像（可观测 / 崩溃恢复参考），
  因为 A 崩溃后存档不会被写，只有 Redis 的占位和超时回收能保证不泄漏、也不超限。
- 占位带 `pending` zset 截止时间；hub 定期扫描（复用 `TimerService`）回收超期占位：
  `DECR reserved`（下限 0）+ `ZREM pending` + 存档镜像回写，并给 A 推一条「加好友超时」通知。

### 3. 添加好友流程（对应你的描述）

```
步骤 1  B 请求：FriendStore.SubmitRequestAsync(B → A)
        Lua 原子：
          - 已是好友 → 拒
          - 已在 inbox:A / sent:B → 幂等返回
          - SCARD(inbox:A) >= MaxPendingRequests → 拒（防骚扰）
          - SCARD(friend:A) + reserved:A >= MaxFriends + extra:A → 拒（此处判断 A 已满）
          - SCARD(friend:B) + reserved:B >= MaxFriends + extra:B → 拒（提前拒，避免 A 白同意）
          - SADD inbox:A B; SADD sent:B A
        → 写入 A 的离线消息（inbox 本身即离线载体）
        → 若 A 在线（presence 有效）：立刻推 client_friend_request 通知

步骤 2  A 上线：FriendService.OnOnline(A)
        → SMEMBERS inbox:A → 推 client_friend_request（未处理申请列表）

步骤 3  A 同意：FriendStore.AcceptReserveAsync(A ← B)
        Lua 原子：
          - inbox:A 必须含 B（否则拒）
          - 再次校验 A：SCARD(friend:A) + reserved:A < MaxFriends + extra:A
          - INCR reserved:A; ZADD pending:A score=now+ReserveTimeout B
        → 存档镜像 PendingFriendReserve += 1（Save()）

步骤 4  跨服确认：FriendService.ConfirmAddAsync(A, B)
        → GET player_route:B
            ├─ 在线：MGET presence:B 有效 → 推 hub:{hubB}:mq = FriendConfirmAdd{A,B}
            └─ 离线：持 RedisHandle.Lock("friend:lock:user:{B}")
                     → MongoProxy.Find 加载 B 存档 → Service 创建离线 B 实例（无 client）
                     → 执行步骤 5 → Save() → 释放锁
        （离线实例只用于写 B 的存档镜像；关系写入本身是 Redis Lua 原子操作）

步骤 5  B 侧确认：FriendStore.ConfirmAddAsync(B ← A)
        Lua 原子：
          - 校验 B：SCARD(friend:B) + reserved:B < MaxFriends + extra:B
          - SADD friend:A B; SADD friend:B A
          - SREM inbox:A B; SREM sent:B A
          - ZREM pending:A B; DECR reserved:A（下限 0）
          - 返回 ok / B_FULL

步骤 6  回执 A：推 hub:{hubA}:mq = FriendConfirmAddResult{A, B, ok}
        → 成功：清除存档镜像 PendingFriendReserve → 更新 A 的好友列表 → 推 client_friend_accept 结果
        → B_FULL：保留申请在 inbox:A（用户可再试），回滚占位，返回明确错误
```

失败补偿：步骤 5 失败、hub 崩溃、锁获取超时 → 统一由「占位超时回收」兜底回滚 A 的 `reserved`。

### 4. 删除好友

```lua
-- RemoveScript，KEYS: friend:A, friend:B, inbox:A, inbox:B, sent:A, sent:B
SREM friend:A B; SREM friend:B A
SREM inbox:A B; SREM inbox:B A; SREM sent:A B; SREM sent:B A
```

双方在线时各推一条 `client_friend_removed`。同步刷新 B 的存档镜像（同上，在线推 hub 队列 / 离线按锁加载）。

### 5. 上下线事件与 presence

- **gate 维护 presence**：`TickClients`（3s）对所有在线用户 `SET presence:{uid} gateId EX 15`；
  连接剔除时用 Lua「GET 值 == 本 gateId 才 DEL」，避免误删同一玩家的新连接。
- **gate 上报下线**：扩展 `ClientDisconnect` 增加 `user_id`，gate 在剔除连接时发该消息到实体所属 hub。
- **hub 维护路由**：`EchoQueryServiceEntity` 后写 `player_route:{uid}`（TTL 60s），`TickClients` 刷新本
  hub 在线玩家的路由。
- **上线**：`OnOnline(uid)` → `SMEMBERS friend:{uid}` → 一次 `MGET presence` 过滤在线好友 → 逐个
  `entity_{friendId}_client_mq` 推 `client_friend_online`。
- **下线**：gate 发 `ClientDisconnect` → hub `OnOffline(uid)` → 同上推 `client_friend_offline`。
- 上下线事件走**不可靠 MQ**（一次性 toast，丢了可接受；避免可靠 MQ 对离线好友无限重投）。

### 6. 协议

玩家协议（`proto/client.proto` + `Consts`）：

| 方法 | 请求 → 响应 | 说明 |
|---|---|---|
| `client_friend_list` | `ClientFriendList` → `ClientFriendListResult` | 好友列表 + 在线状态 + 当前上限 |
| `client_friend_requests` | `ClientFriendRequests` → `ClientFriendRequestsResult` | 待处理申请 |
| `client_friend_send_request` | `ClientFriendSendRequest` → `ClientFriendSendRequestResult` | 发申请（离线消息） |
| `client_friend_accept` | `ClientFriendAccept` → `ClientFriendAcceptResult` | 同意 → 占位 → 跨服确认 |
| `client_friend_reject` | `ClientFriendReject` → `ClientFriendRejectResult` | 拒绝 |
| `client_friend_remove` | `ClientFriendRemove` → `ClientFriendRemoveResult` | 删除好友 |

通知（hub → 客户端）：`client_friend_request`（收到申请 / 上线待处理）、`client_friend_online`、
`client_friend_offline`、`client_friend_added`、`client_friend_removed`、`client_friend_accept_timeout`。

跨 hub 协议（`proto/hub_hub.proto`）：`FriendConfirmAdd{A,B}` / `FriendConfirmAddResult{A,B,Code}`
经 `hub:{hubId}:mq` 传递。

`FriendInfo`：`user_id`、`online`、`display_name`、`avatar`（展示信息由
`Service.ResolveFriendDisplayAsync` 批量填充，未提供时为空）。

### 7. 工程布局

- 新建 `abelkhan/friend`（namespace `friend`，仿 leaderboard）：`FriendSettings` / `FriendKeys` /
  `FriendModels` / `FriendStore`（5 个 Lua 脚本 = 申请 / 占位 / 确认 / 回滚 / 删除）。
- hub：`HubConfig.Friend`、`MainClass` 注入 store + 启动 `hub:{hubId}:mq` 消费 + 占位超时扫描 +
  路由刷新；`Service.Friend` + 展示钩子；`PlayerFriend.cs` 注册 6 个协议；
  `FriendService.cs` 处理 OnOnline / OnOffline / ConfirmAdd / 离线实例加载。
- gate：presence 刷新与释放、`ClientDisconnect` 带 user_id 上报。
- 冒烟测试 `abelkhan/tests/FriendSmoke`：申请→同意占位→确认→列表；A 满拒申请；B 满回执失败并回滚；
  占位超时回收；删除；extra 扩容后重新可加。

### 8. 明确推迟（deferrals）

- 申请时间戳展示（inbox 用 set，要排序改 zset）。
- 黑名单、好友备注/分组、最近互动、跨游戏好友。
- 好友位发放的后台页面（游戏调 `FriendStore.SetExtraLimitAsync` 即可）。

## Open items

（无 —— 产品与技术决策已确认，设计待批准后进入实现。）
