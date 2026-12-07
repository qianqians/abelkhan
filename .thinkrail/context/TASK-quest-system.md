---
id: task-quest-system
type: task-spec
status: draft
title: 任务系统（可配置触发 / 进度 / 完成条件 + 任务链）
---

## Purpose

新增通用任务系统：任务用数据配置「触发条件 / 进度条件 / 完成条件」，玩家推进进度，
完成后按配置触发下一级任务（任务链）。

## Request

1. 可配置的任务触发条件。
2. 可配置的任务进度条件。
3. 可配置的任务完成条件。
4. 当前任务完成触发下一级任务。

## Orient（代码现状）

- 仓库里**没有通用任务系统**；`guild` 的 `GuildTaskCatalog` 是帮会维度（只有 target + 进度上报），
  没有条件模型、没有任务链，不能复用为玩家任务。
- **可编程配置的现成范式**：`hub.inventory.ItemCatalog`、`guild.GuildTaskCatalog`
  （`IXxxCatalog` + `Register` + `Empty`）。任务目录照这个形状做。
- **进度上报范式**：`GuildService.AddTaskProgressAsync` 已证明「游戏上报 → 框架累计 → 达标回调」可行。
- **玩家级持久化**：`friend` 的「Redis 权威 + 存档镜像」可沿用。任务进度是高频写 + 强归属玩家，
  放 Redis 比每次全量落玩家存档合适。
- **并发前提**：同一个玩家的 hub 请求在 `Actor` 队列里串行执行，且一个玩家同时只在一个 hub 上——
  所以「读状态 → 算增量 → 写回」按玩家串行是安全的（不需要跨 key 大 Lua）。
- 协议惯例：`proto/client.proto` + `Consts` + `Player.RegisterXxxRequest` + `Service` 注入。

## Product（已确认）

- **条件模型：纯自定义事件**。框架只认 `(type, key, mode, target)`，所有语义（击杀 / 等级 / 对话 /
  到达场景…）都由游戏定义并通过 `ReportEvent(type, key, amount)` 上报。
- **触发方式**：`AutoAccept` 开关——自动接取的满足触发条件即激活；非自动的进入「可接列表」等玩家手动接。
- **进度 vs 完成**：进度条件是**计数器**（可累计），完成条件是**门槛**（不需累计，完成时判定）。
- **任务链**：`NextQuestIds` 多值，完成时按顺序判定后继任务的触发条件，命中第一个即接取（决定分支优先级）。

## Design

### 1. 条件模型（地基）

```csharp
public enum QuestConditionMode
{
    Count = 1,  // 累加：prog += amount（击杀 10 只）
    Max   = 2,  // 取最大值：prog = max(prog, amount)（等级达到 10 —— 上报的是等级本身，不是 +1）
    Flag  = 3,  // 布尔：只要发生过就为真（和 NPC 对过话）
}

public sealed record QuestCondition(
    string Type,                       // 游戏定义的事件类型，如 "kill" / "level" / "talk"
    string Key,                        // 事件 key，如 "goblin" / "10" / "npc_7"
    QuestConditionMode Mode = QuestConditionMode.Count,
    long Target = 1);
```

`Mode` 是这套「纯自定义事件」能不能落地的关键：**等级 / 战力这类是「绝对值」而不是「+1」**，
没有 `Max` 就只能靠游戏自己在上报前算差值，非常容易配错。

### 2. 玩家事件状态（触发 / 完成条件的数据源）

玩家有一个「见过的事件」状态字典：`type|key → value`（按 `Mode` 更新：累加 / 取最大 / 置 1）。
- **触发条件**按它判定（「等级事件达到 10」= `level/max/10`）；
- **完成条件**里的门槛也按它判定（「和 NPC 对过话」= `talk/flag`）；
- 进度条件**不用**它，而是各自独立计数（见下）。

### 3. 任务定义

```csharp
public sealed record QuestDefinition(
    string QuestId,
    string Title,
    string Description = "",
    bool AutoAccept = true,                                  // 满足触发条件后自动接取 vs 进可接列表
    IReadOnlyList<string> RequireQuests = [],                // 前置任务必须已完成
    IReadOnlyList<QuestCondition> TriggerConditions = [],    // 触发条件（对事件状态求值）
    IReadOnlyList<QuestCondition> ProgressConditions = [],   // 进度条件（独立计数）
    IReadOnlyList<QuestCondition> CompletionConditions = [], // 完成门槛（对事件状态求值 / 走钩子）
    IReadOnlyList<string> NextQuestIds = [],                 // 完成后按顺序挑一个接
    string RewardKey = "");                                  // 奖励标识，交给游戏钩子
```

三者分工：

| | 数据源 | 语义 |
|---|---|---|
| 触发条件 | 玩家事件状态 | 满足 + 前置任务都完成 + 未进行中 + 未完成 → 可接 / 自动接 |
| 进度条件 | 该任务自己的计数器 | 任务进行中时，匹配到的事件累加；**全部达到 Target 才算进度满** |
| 完成条件 | 玩家事件状态（或游戏钩子） | 门槛，不累计；完成时判定 |

**完成条件里的「需要检查实时状态」的情况**（例如「背包里要有 5 个药水」）：
配置成 `Mode = Flag` 的门槛 + 重写 `Service.CheckQuestCondition(...)` 返回实际判定，
框架在完成时逐条问游戏。这样「纯自定义事件」不必为了背包状态这种查询破例。

### 4. 流程

```
游戏上报 ReportEvent(type, key, amount)
  ├─ 更新玩家事件状态（Count / Max / Flag）
  ├─ 遍历进行中的任务：匹配到的进度条件累加
  ├─ 遍历任务目录：触发条件满足 且 前置完成 且 未完成/未进行 → 可接（AutoAccept 则直接接取）
  └─ 进行中任务的进度满了 → 若配置允许自动完成则直接判定完成，否则等玩家点完成

玩家 client_quest_complete {quest_id}
  ├─ 校验进行中 + 进度全满 + 完成门槛全满足
  ├─ 标记完成（记录完成时间）
  ├─ 按 NextQuestIds 顺序判定后继任务的触发条件，命中第一个 → 接取（分支优先级）
  ├─ 再跑一次全局触发判定（支线/并行任务）
  └─ 回调 Service.OnQuestCompletedAsync → 游戏发奖（RewardKey）
```

触发判定在三个时机跑：**上线 / 每次事件上报 / 任务完成后**。

> `NextQuestIds` 与「前置任务」的关系：`RequireQuests` 保证顺序，`NextQuestIds` 只决定
> **多个后继同时满足时先接哪个**（以及给客户端展示任务链）。二者都配置时不会打架。

### 5. Redis 结构（统一 `{quest}` hash tag）

| Key | 类型 | 说明 |
|---|---|---|
| `quest:{quest}:event:{userId}` | hash | `type|key → value`（玩家事件状态） |
| `quest:{quest}:active:{userId}` | hash | `questId → JSON`（进度 dict + 接取时间） |
| `quest:{quest}:done:{userId}` | hash | `questId → 完成时间` |
| `quest:{quest}:progress:{userId}` | hash | `questId|type|key → 进度`（完成后清理该任务的行） |

`QuestSettings`：`KeyPrefix`、`MaxActiveQuests`（同时进行中上限，防配置错误刷爆）、
`MaxDoneQuests`（完成记录上限）、`AutoCompleteWhenReady`（进度满 + 门槛满足是否自动完成，默认 false）。

### 6. 协议

| 方法 | 说明 |
|---|---|
| `client_quest_list` | 进行中（含进度）+ 可接列表 + 完成统计 |
| `client_quest_accept {quest_id}` | 手动接取（校验触发条件） |
| `client_quest_complete {quest_id}` | 提交完成（校验进度 + 门槛） |
| `client_quest_updated_notify` | 进行中任务的进度 / 新可接 / 完成（客户端增量刷新） |

`QuestInfo`：`quest_id` / `title` / `description` / `status` / `progress[]`（每条含 type/key/current/target）/
`next_quest_ids` / `reward_key`。

### 7. 游戏侧接口（需求「可配置」的落点）

```csharp
// 1) 注册任务目录（从配置表 / JSON / 数据库读进来即可）
var catalog = new QuestCatalog();
catalog.RegisterRange(QuestConfigLoader.Load("quests.json"));

// 2) 上报事件（游戏里到处调，框架只认 type/key/amount）
await questService.ReportEventAsync(userId, "kill", "goblin", 1);
await questService.ReportEventAsync(userId, "level", "", level, QuestConditionMode.Max);
await questService.ReportEventAsync(userId, "talk", "npc_7", 1, QuestConditionMode.Flag);

// 3) 发奖 + 可选的自定义完成判定
protected internal override Task OnQuestCompletedAsync(QuestCompletion c);      // 发奖励
protected internal override bool CheckQuestCondition(Player p, QuestDefinition q, QuestCondition c); // 实时状态门槛
```

### 8. 工程布局

- 新建 `abelkhan/quest`（namespace `quest`）：`QuestModels`（条件/状态/结果码）、`QuestSettings`、
  `QuestKeys`、`QuestCatalog` + `QuestDefinition`、`QuestStore`（事件状态 / 进行中 / 完成 / 进度）。
- hub：`Quest/QuestService.cs`（条件匹配、触发判定、完成与链式激活、发奖钩子）、
  `Quest/PlayerQuest.cs`（4 个协议）。
- `Service`：`Quest` 注入 + `QuestCatalog` 属性 + 2 个钩子。
- `MainClass`：构造注入 + 下线清理。
- 冒烟测试 `abelkhan/tests/QuestSmoke`：三种 Mode 的事件状态更新、进度累计与满、
  触发自动接取 vs 可接、完成门槛、Hook 门槛、完成后按 NextQuestIds 顺序接后继、
  前置任务 gating、同事件驱动多个任务、完成后进度清理。
- 文档 `docs/quest.md`。

### 9. 明确推迟（deferrals）

- 放弃任务、任务时间限制 / 每日重置、任务奖励直接发放（本次只给 `RewardKey` 钩子）。
- 任务分类 / 章节 / 排序字段、任务追踪（当前追踪哪一条）。
- 事件回放（老玩家补算历史事件）：目前只统计接入后上报的事件。
- 任务进度共享给队伍 / 帮会（`guild` 的帮会任务那套独立）。

## Open items

（无 —— 产品决策已确认，设计待批准后进入实现。）
