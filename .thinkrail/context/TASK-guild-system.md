---
id: task-guild-system
type: task-spec
status: draft
title: 联盟/帮会系统（创建 / 帮会频道 / 帮会任务）
---

## Purpose

新增联盟/帮会系统：玩家创建帮会、帮会成员在帮会频道聊天、帮主发布帮会任务，
并提供可编程配置默认帮会任务的接口。

## Request

1. 玩家创建帮会。
2. 玩家可以发送聊天消息到帮会频道。
3. 帮主可以发布可选的帮会任务。
4. 留出接口，可以编程配置默认的帮会任务。

## Orient（代码现状）

- **帮会频道几乎是现成的**：聊天系统已有 `ChatScope.Guild` 作用域（冷却、历史、跨 hub 扇出、
  昵称冗余都做好了），只要求拿到帮会 id。帮会系统只要在入帮/退帮时同步作用域即可。
- **帮会数据存活在哪**：`hub.GlobalEntity`（Redis + Mongo）是框架给的全局实体基类，但仓库里
  **没有任何地方实例化它**；`shop` / `friend` 都是 Redis 权威。本次同样走 Redis。
- **可编程配置的现成范式**：`hub.inventory.ItemCatalog`（`IItemCatalog` + `Register` + `Empty`），
  帮会任务目录照这个形状做。
- 成员上限：`FriendSettings.MaxFriends` + `extra` 那套已验证（全局默认 + 可扩展位）。
- 跨 hub 通知：`presence:{userId}` + `entity_{userId}_client_mq`（好友 / 聊天已验证可投递）。
  **不需要新的跨 hub 通道**：帮会写操作都是 Redis Lua 原子，通知按 presence 推给在线成员。

## Product（已确认）

- **入帮方式**：邀请（帮主/副帮主发起，被邀请人接受）+ 申请审批（玩家申请，有权限的人批）。
- **权威存储**：Redis（Lua 原子），Mongo 不参与。
- **任务边界**：框架负责「任务目录注册 → 帮主发布/取消 → 成员领取 → 进度累计 → 完成判定」；
  **具体进度由游戏上报，奖励由游戏钩子发放**。
- **职位**：帮主 / 副帮主 / 成员 三级；人数上限 = 全局默认 + 帮会自身附加（可扩展）；
  转让、解散、改名一并提供。

## Design

### 1. Redis 结构（统一 `{guild}` hash tag，跨 key Lua 安全）

| Key | 类型 | 说明 |
|---|---|---|
| `guild:{g}:seq` | string | 帮会 id 自增（`INCR` → `G1`、`G2`…） |
| `guild:{g}:info:{guildId}` | hash | `name` / `leaderId` / `notice` / `level` / `memberCapExtra` / `createTime` |
| `guild:{g}:members:{guildId}` | hash | `userId → role`（1 成员 / 2 副帮主 / 3 帮主） |
| `guild:{g}:name:{nameKey}` | string | 帮会名 → guildId（名字唯一性；`nameKey` 为小写归一化） |
| `guild:{g}:player:{userId}` | string | userId → guildId（一人一会；快速查询） |
| `guild:{g}:invites:{userId}` | hash | `guildId → inviterId`（收到的邀请，可能有多个帮会） |
| `guild:{g}:applies:{guildId}` | hash | `userId → 申请时间` |
| `guild:{g}:tasks:{guildId}` | hash | `taskId → JSON 状态`（已发布任务） |
| `guild:{g}:taskMembers:{guildId}:{taskId}` | set | 已领取的 memberId |
| `guild:{g}:taskProgress:{guildId}:{taskId}` | hash | `memberId → 进度`（帮会共享任务用保留键 `_`） |
| `guild:{g}:index` | set | 全部 guildId（列表 / 后台用） |

`GuildSettings`：`KeyPrefix`、`MaxMembers`（全局默认 50）、`MaxOfficers`、`MaxApplications`、
`MaxInvites`、`NameMinLength` / `NameMaxLength`、`DefaultTaskIds`（新建帮会自动发布的任务）。

### 2. 职位与权限

| 操作 | 帮主 | 副帮主 | 成员 |
|---|:--:|:--:|:--:|
| 邀请 / 审批申请 / 拒绝 | ✓ | ✓ | — |
| 踢成员 | ✓ | ✓（不能踢副帮主/帮主） | — |
| 设置副帮主（升/降） | ✓ | — | — |
| 改公告 / 改名 | ✓ | — | — |
| 转让帮主 / 解散 | ✓ | — | — |
| 发布 / 取消帮会任务 | ✓ | 按任务定义（默认仅帮主） | — |
| 领取任务 / 上报进度 | ✓ | ✓ | ✓ |
| 退出帮会 | 需先转让或解散 | ✓ | ✓ |

### 3. 帮会任务（核心：可编程目录 + 状态流转）

**可编程的任务目录**（对应需求 4）：

```csharp
// 仿 ItemCatalog：游戏在启动时把默认任务注册进来，热重载可 Clear() 后重注册
public interface IGuildTaskCatalog
{
    bool TryGet(string taskId, out GuildTaskDefinition? definition);
    IReadOnlyCollection<GuildTaskDefinition> All { get; }
}

public sealed record GuildTaskDefinition(
    string TaskId,
    string Title,
    string Description = "",
    long Target = 1,             // 进度达到 Target 即完成
    bool PerMember = true,       // true = 每人各自领取/各自进度；false = 帮会共享一份
    bool OfficerCanPublish = false,
    int MinGuildLevel = 0,
    string RewardKey = "");      // 奖励标识，交给游戏钩子处理
```

**生命周期**：

```
帮会创建 ──自动发布 GuildSettings.DefaultTaskIds 里的任务（目录里存在才发）
帮主发布 client_guild_task_publish { task_id }   → 状态 published
成员领取 client_guild_task_accept { task_id }    → 写入领取集合 + 进度 0
游戏上报 GuildService.AddTaskProgress(guildId, taskId, memberId, delta)
        → HINCRBY 进度 → 达到 Target 时置 finished，回调 Service.OnGuildTaskCompletedAsync
帮主取消 client_guild_task_cancel { task_id }    → 状态 cancelled
```

**框架 / 游戏的职责边界**：

- 框架：目录注册、发布/取消、领取、进度存取、完成判定、通知；
- 游戏：什么时候加进度（`AddTaskProgress`）、完成了发什么奖励
  （`OnGuildTaskCompletedAsync(GuildTaskCompletion)`：拿 guildId / taskId / memberId / definition，
  可以走邮件、可以直接发背包）。

### 4. 帮会频道（复用聊天系统）

不做新东西，只把帮会 id 喂给聊天：

- 帮会系统在 `OnOnlineAsync` / 入帮 / 退帮 / 解散 / 被踢时同步：
  `player.SetChatScope(ChatScope.Guild, guildId)` 或 `(null)`。
- 聊天侧新增一个注入点，避免游戏钩子与帮会系统抢 `GetChatScope`：

```csharp
// hub/Chat/ChatService.cs
public Func<Player, string?>? GuildScopeResolver { get; set; }   // 由 MainClass 在启用帮会时注入
// ResolveScope: ChatScope.Guild => GuildScopeResolver?.Invoke(player) ?? player.GetChatScope(Guild)
```

### 5. 协议

| 方法 | 说明 |
|---|---|
| `client_guild_info` | 我的帮会：信息 / 成员（id+职位+在线）/ 已发布任务 + 我的进度 / 待审批数 / 待处理邀请 |
| `client_guild_create {name}` | 创建帮会（名字唯一、非空、长度校验 + 游戏校验钩子） |
| `client_guild_rename {name}` | 改名（帮主） |
| `client_guild_notice {content}` | 改公告（帮主） |
| `client_guild_invite {user_id}` | 邀请（帮主/副帮主） |
| `client_guild_apply {guild_id}` | 申请加入 |
| `client_guild_applies` | 待审批申请列表（帮主/副帮主） |
| `client_guild_approve {user_id, accept}` | 同意 / 拒绝申请 |
| `client_guild_invite_reply {guild_id, accept}` | 处理自己收到的邀请 |
| `client_guild_leave` | 退出（帮主必须先转让或解散） |
| `client_guild_kick {user_id}` | 踢人 |
| `client_guild_set_role {user_id, role}` | 升/降副帮主（帮主） |
| `client_guild_transfer {user_id}` | 转让帮主 |
| `client_guild_disband` | 解散 |
| `client_guild_task_publish {task_id}` / `client_guild_task_cancel {task_id}` | 发布 / 取消任务 |
| `client_guild_task_accept {task_id}` | 领取任务 |

通知（hub → 客户端）：`client_guild_updated_notify`（成员/职位/信息变动 → 客户端刷新）、
`client_guild_invited_notify`（收到邀请）、`client_guild_removed_notify`（被踢 / 解散）、
`client_guild_task_updated_notify`（任务发布 / 取消 / 完成）。

错误码（`GuildCodes`）：`already_in_guild` / `not_in_guild` / `name_taken` / `name_invalid` /
`not_found` / `member_full` / `no_permission` / `target_in_guild` / `target_not_in_guild` /
`leader_must_transfer` / `task_unknown` / `task_published` / `task_not_published` /
`task_already_accepted` / `apply_full` / `invite_full` / `blocked`（游戏钩子拒绝）。

### 6. 游戏钩子（`Service`）

```csharp
// 创建帮会的额外校验（等级 / 花费 / 冷却），返回非空字符串 = 拒绝原因
protected internal virtual string? CheckGuildCreate(Player player, string name) => null;

// 帮会任务完成：发奖 / 记日志（可能在成员离线时触发，所以只给 id，不保证有人物实例）
protected internal virtual Task OnGuildTaskCompletedAsync(GuildTaskCompletion completion) => Task.CompletedTask;

// 展示信息（帮会频道 / 成员列表里的昵称头像）
protected internal virtual Task<IReadOnlyDictionary<string, GuildDisplay>> ResolveGuildDisplayAsync(
    IReadOnlyCollection<string> userIds) => ...;
```

### 7. 工程布局

- 新建 `abelkhan/guild`（namespace `guild`）：`GuildSettings` / `GuildModels`（`GuildRole` /
  `GuildInfo` / `GuildMember` / `GuildTaskState` / `GuildCodes`）/ `GuildKeys` / `GuildTaskCatalog` +
  `GuildTaskDefinition` / `GuildStore`（约 14 段 Lua：创建 / 邀请 / 申请 / 审批 / 接受邀请 / 退出 /
  踢人 / 设职位 / 转让 / 解散 / 改名 / 公告 / 发布任务 / 取消 / 领取 / 加进度）。
- `hub/Chat/ChatService.cs`：新增 `GuildScopeResolver`。
- hub：`Guild/GuildService.cs`（成员缓存 + 通知 + 任务进度）、`Guild/PlayerGuild.cs`（16 个协议 +
  `GuildId` / `GuildRole` 镜像）、`Service`（`Guild` + 3 个钩子）、`MainClass`（构造注入 +
  注册任务目录 + 下线清理）。
- 冒烟测试 `abelkhan/tests/GuildSmoke`：创建/重名/一人一会、邀请→接受、申请→审批、上限、
  权限拒绝、踢人/退出、转让、解散（成员 key 全清）、任务发布/领取/进度/完成回调/取消、
  默认任务在创建时自动发布。
- 文档 `docs/guild.md`。

### 8. 明确推迟（deferrals）

- 帮会等级 / 经验 / 帮会资金 / 建筑、职位四级与细粒度权限位。
- 帮会搜索与排行榜（可按 `guild:{g}:index` + 成员数自己做；`leaderboard` 已可复用）。
- 联盟（多帮会）与帮会战。
- 帮会日志（审计 / 踢人记录）。
- 任务进度的时间限制、每日重置、进度共享给全帮的排行榜。

## Open items

（无 —— 产品决策已确认，设计待批准后进入实现。）
