---
id: task-chat-system
type: task-spec
status: draft
title: 聊天系统（可配置频道群发 + 好友点对点）
---

## Purpose

新增聊天系统：**频道聊天**（频道在代码里声明，按「作用域」把消息群发给该作用域内的玩家：
当前场景 / 帮会 / 门派 / 全区 / 全服）与**点对点私聊**（不限好友、仅在线）。

## Request

1. 可配置的聊天频道，以 group 为基准群发。
2. 基于好友的点对点通信。

## Orient（代码现状）

- `hub.Group`：`Service` 内持有的「本 hub + 本 service 的全部在线客户端」列表，`Group.Notify` 已是
  逐 client 的群发实现。但它**只覆盖本进程**、且不区分频道——真正的 group 应该是
  `(频道, 作用域)` 的成员集合，`Group` 只能当作「本 hub 内推送的候选集」。
- `GateForwardHubCallGlobal`：gate 收到后向**该 gate 上所有连接**广播（不按 hub / 频道区分），
  粒度太粗，不能用于频道群发。
- 跨 hub 推给指定玩家：`entity_{userId}_client_mq`（gate 按 userId 找连接）——好友系统已验证可用。
- 在线标记：`presence:{userId}`（gate 维护，值 `gateId|entityId`）。
- 好友关系已在 Redis（`friend` 工程）——本次**不用于鉴权**（按需求私聊不限好友）。
- `core.RedisHandle` 目前只封装了命令执行，**没有 pub/sub**；跨 hub 广播需要补一个 publish / subscribe
  封装（并在 `Recover` 重连后自动重新订阅）。
- 配置型子系统惯例：`shop` / `leaderboard` / `friend`；协议惯例 `proto/client.proto` + `Consts` +
  `Player.RegisterXxxRequest` + `Service` 注入。

## Product（已确认）

- **频道来源**：在逻辑层初始化（代码里声明），不是 admin 后台配。内置作用域：
  当前场景 / 帮会 / 门派 / 全区 / 全服。
- **跨 hub**：Redis 跨 hub 广播；每个 hub 只推给本地在线且命中该作用域的玩家。
- **聊天记录**：每个频道一个 Redis list，保留最近 N 条（可配），进频道可拉最近几条。
- **点对点**：不限好友、仅在线（对方不在线直接返回错误，不存离线消息）。

## Design

### 1. 频道模型（代码声明）

```csharp
public enum ChatScope
{
    Scene,   // 当前场景（含实例：scene:1001:3）
    Guild,   // 帮会
    Sect,    // 门派
    Zone,    // 全区
    Server,  // 全服
}

public sealed record ChatChannel(
    string Id,             // 客户端用的频道 id，如 "guild"
    string Name,           // 展示名，如 "帮会"
    ChatScope Scope,
    int CooldownMs,        // 同频道发言间隔（防刷），0 = 不限
    int HistoryCount);     // 保留条数，0 = 不存历史
```

`ChatSettings`：

```csharp
new ChatSettings
{
    KeyPrefix = "",
    ZoneId = "zone-1",       // 全区作用域的 id
    ServerId = "server-1",   // 全服作用域的 id
    MaxLength = 200,         // 单条消息最大字符数
    Channels = {
        new("world",  "世界", ChatScope.Zone,   3000, 100),
        new("server", "全服", ChatScope.Server, 5000, 100),
        new("guild",  "帮会", ChatScope.Guild,  1000,  50),
        new("sect",   "门派", ChatScope.Sect,   1000,  50),
        new("scene",  "当前", ChatScope.Scene,  1000,   0),
    },
}
```

**作用域解析**：框架负责 `Zone` / `Server`（用配置里的常量 id）；
`Scene` / `Guild` / `Sect` 需要游戏提供钩子：

```csharp
// hub/Service.cs
protected internal virtual string? ResolveChatScope(string userId, ChatScope scope) => null;
```

返回 null 表示「该玩家不属于这个作用域」（例如没有帮会）→ 发言返回错误。

### 2. 成员索引（本 hub 内）

跨 hub 广播到达后，每个 hub 要判断「本地哪些玩家属于这个 `(channelId, scopeId)`」。
每收到一条消息就逐人调用钩子太贵，所以**在本地缓存玩家作用域**：

- 登录：`ChatService.OnOnlineAsync(player)` 调用钩子解析一次 `Scene/Guild/Sect`，写入
  `_scopes[userId]` 与索引 `_members[routingKey]`（`routingKey = channelId:scopeId`）。
- 变化：游戏在切场景 / 加入或退出帮会 / 转门派时调用
  `player.SetChatScope(ChatScope.Guild, "guild-9")`（`null` = 退出），框架增量更新索引。
- 下线：`OnOfflineAsync` 从索引移除。
- `Zone` / `Server` 作用域不建索引（每个在线玩家都是成员），广播时直接遍历本地在线玩家。

### 3. 发言流程（跨 hub 扇出）

```
客户端 client_chat_send { channel_id, content }
  → 校验：频道存在 / 内容非空且不超长 / 冷却（Redis SET NX PX，跨进程生效）
  → 作用域解析：ResolveChatScope(...) == null → 返回 "not_in_scope"
  → 组装 ChatEntry（发送时把 sender_name / avatar 冗余进去，避免接收方逐条解析）
  → 可选：游戏内容过滤钩子
  → 写历史（HistoryCount > 0）：LPUSH + LTRIM（单 Lua）
  → Redis PUBLISH chat:{prefix}:broadcast  ← ChatBroadcast{channel_id, scope_id, entry}
  → 每个 hub（含发送方）收到 → 查本地索引 → 逐人 entity_{userId}_client_mq 推
      client_chat_message_notify
  → 发送方同时收到 client_chat_send_result（带回自己的消息 id / 时间）
```

- **为什么发送方也走订阅**：一条路径更好维护；本 hub 自己也会收到自己的广播，索引里包含自己。
- **为什么用 pub/sub 而不是 hub 队列扇出**：不需要维护 hub 注册表、一条消息只写一次。
  代价是瞬时断线的 hub 会丢这几条实时消息——聊天是实时语义，可接受。
- `RedisHandle` 需新增 `Publish / Subscribe`，并在 `Recover` 重连后自动重新订阅（复用
  `RedisConnectionHelper.Recover` 已有的 `afterRecover` 回调）。

### 4. 点对点私聊

```
client_chat_private { to_user_id, content }
  → 校验：非空、不超长、不能发给自己、冷却（独立的一个 cooldown key）
  → 读 presence{to_user_id}：不在线 → 返回 "offline"（按需求不存离线消息）
  → 推 entity_{to}_client_mq → client_chat_private_notify{ from, content, time }
  → 返回 client_chat_private_result
```

`presence` 里带 `entityId`，所以跨 hub 也能投递（与好友系统同一条通道）。
私聊不写历史、不进频道索引。

### 5. Redis 结构

| Key / Channel | 类型 | 说明 |
|---|---|---|
| `chat:{prefix}:history:{channelId}:{scopeId}` | list | 频道历史，`LPUSH` 最新在前，`LTRIM` 到 N 条 |
| `chat:{prefix}:cd:{userId}:{channelId}` | string | 发言冷却（`SET NX PX cooldown`） |
| `chat:{prefix}:cd:pm:{userId}` | string | 私聊冷却 |
| `chat:{prefix}:broadcast` | pub/sub | 跨 hub 频道广播 |

多游戏共用一个 Redis 时用 `ChatSettings.KeyPrefix` 隔离。

### 6. 协议（`proto/client.proto` + `Consts`）

| 方法 | 请求 → 响应 | 说明 |
|---|---|---|
| `client_chat_channels` | `ClientChatChannels` → `ClientChatChannelsResult` | 可用频道列表（含冷却 / 保留条数） |
| `client_chat_send` | `ClientChatSend` → `ClientChatSendResult` | 频道发言 |
| `client_chat_history` | `ClientChatHistory` → `ClientChatHistoryResult` | 拉该频道最近 N 条（服务端自己解析作用域） |
| `client_chat_private` | `ClientChatPrivate` → `ClientChatPrivateResult` | 点对点私聊 |
| `client_chat_message_notify` | notify | 频道消息 |
| `client_chat_private_notify` | notify | 私聊消息 |

`ChatEntry` 字段：`message_id` / `channel_id` / `sender_id` / `sender_name` / `sender_avatar` /
`content` / `send_time`（Unix 毫秒）。

错误码：`unknown_channel` / `empty_content` / `too_long` / `cooldown` / `not_in_scope` /
`self_target` / `offline` / `blocked`（内容过滤拒绝）。

### 7. 工程布局

- 新建 `abelkhan/chat`（namespace `chat`，仿 leaderboard/friend）：`ChatSettings` / `ChatModels` /
  `ChatKeys` / `ChatStore`（历史、冷却、publish）。
- `core/RedisHandle.cs`：新增 `Publish` / `Subscribe`（重连后自动重订阅）。
- hub：`HubConfig.Chat`、`MainClass` 注入 + 订阅 `chat:{prefix}:broadcast`；
  `Service.Chat` + 两个钩子（`ResolveChatScope` / `FilterChatContent`）+ 展示信息钩子；
  `ChatService`（成员索引 + 广播路由 + 私聊）；`PlayerChat.cs`（协议 + `SetChatScope`）。
- 冒烟测试 `abelkhan/tests/ChatSmoke`：冷却、历史写入与裁剪、历史读取顺序、pub/sub 往返、
  作用域 key 生成。
- 文档 `docs/chat.md`。

### 8. 明确推迟（deferrals）

- 敏感词 / 禁言 / 拉黑（用 `FilterChatContent` 钩子可先接一个实现，框架不内置词库）。
- 系统公告频道（只读，GM 发）。
- 私聊历史、离线私聊、会话未读数。
- 富文本 / 表情 / 语音 / 图片消息（`content` 目前是纯文本）。
- 频道发言日志落 MongoDB（审计 / 举报）。

## Open items

（无 —— 产品决策已确认，设计待批准后进入实现。）
