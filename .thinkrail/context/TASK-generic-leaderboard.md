---
id: task-generic-leaderboard
type: task-spec
status: done
title: 基于 Redis ZSET 的通用排行榜（hub 侧）
---

## Purpose

在 hub 侧新增一个基于 Redis ZSET 的通用排行榜：游戏可以按 `board_id` 区分多个榜，
玩家可以「打榜（上报分数）」和「拉取排行榜」（按名次区间拉取，以及查询自己的名次）。

## Request

1. 排行榜逻辑放在 hub 侧（客户端只发协议，不参与排序/存储）。
2. 提供打榜：玩家上报分数。
3. 提供拉榜：拉取 `[start, end)` 名次区间 + 查询指定玩家的名次。

## Orient（代码现状）

- 框架：abelkhan（C# / .NET 10），protobuf 序列化，consul 服务发现，Redis + MongoDB。
- `core.RedisHandle` 已封装 Redis 连接/重连与 `Execute<T>` 通用入口；尚无 ZSET 便捷方法，
  但 `shop.ShopStore` 直接经 `Execute` 调 `db.SortedSet*` / `ScriptEvaluateAsync`，沿用该模式。
- 功能模块惯例：`shop`（独立工程，`namespace shop`：`ShopStore` + `ShopKeys` + `ShopSettings` + models，
  hub 与 admin 共用）；`Inventory`（`namespace hub.inventory`，放 hub 工程内）。
- 协议惯例：`proto/client.proto` 定义 `ClientXxx` / `ClientXxxResult`；`consts.Consts` 定义方法名字符串；
  `hub.Player` 里 `RegisterXxxRequest(service)` 用 `RegisterRequest<T0,T1>` 注册；`Service.EchoQueryServiceEntity`
  创建玩家后统一挂处理器。
- `Service` 已持有 `GlobalMailBox` / `ShopStore`，由 `MainClass` 启动时注入到每个 service。

## Product（已确认的决策）

- **计分方式**：仅保留最高分。打榜走 `ZADD GT`，新分低于历史最高分时不更新、不降名次。
- **榜单条目**：附带玩家展示信息。条目含 `member_id` + `rank` + `score` + `display_name` + `avatar`；
  展示信息由游戏提供一个「按 userId 批量解析档案」的钩子，未提供时展示字段为空。
- **多榜**：按 `board_id` 区分多个榜（通用）；每个榜是 Redis 里一个独立 ZSET。
- **重置**：提供「重置排行榜」接口 —— store 级 `ResetAsync(boardId)`（清空整个榜）+ 客户端协议
  `ClientLeaderboardReset`（默认被权限钩子拒绝，游戏按需放开给 GM/管理员）。
- **拉榜**：`[start, end)` 名次区间（0-based，左闭右开）+ 查询指定成员名次。
- **名次**：1-based，降序（分数高者第 1）。

## Design

### 1. 存储模型（Redis ZSET）

- key：`{prefix}leaderboard:{boardId}`；member = `userId`；score = double（proto 用 `double`，注意 2^53 精度上限）。
- 每个榜一个 ZSET，单 key 操作，无需跨 key Lua / hash tag。
- 打榜：单 key Lua 原子执行 `ZADD GT` + 可选裁剪（`ZREMRANGEBYRANK` 只保留 top N）+ `ZREVRANK`，
  一次往返返回「是否新增/更新 + 当前名次」。
- 拉榜：`ZREVRANGE start (end-1) WITHSCORES`（降序）+ `ZCARD`（总数，供客户端分页）。
- 名次：`ZREVRANK`（0-based）+ 1；不在榜上返回 rank = 0。
- 重置：`DEL`。

### 2. 工程布局：新增 `abelkhan/leaderboard`（namespace `leaderboard`，仿 shop）

- `LeaderboardSettings`：`KeyPrefix`、`MaxEntries`（裁剪上限，0 = 不裁剪）、`RangePageLimit`（单次拉榜最大条数）。
- `LeaderboardKeys`：`Board(boardId)`。
- `LeaderboardStore`（Redis 层，用 `_redis.Execute`）：
  - `SubmitAsync(boardId, memberId, score)` → `(added, rank)`
  - `GetRangeAsync(boardId, start, end)` → 有序 `(memberId, score)` + `total`
  - `GetRankAsync(boardId, memberId)` → rank（0 = 不在榜）
  - `CountAsync(boardId)` → 总人数
  - `ResetAsync(boardId)` → 清空
- models：`LeaderboardEntry(memberId, score, rank)`、`LeaderboardDisplay(Name, Avatar)`。
- `hub.csproj` 增加对 `leaderboard.csproj` 的引用。

### 3. hub 侧接入

- `HubConfig.Leaderboard`（`LeaderboardSettings`）；`MainClass` 启动时 `new LeaderboardStore(_redis, cfg.Leaderboard)`，
  `RegisterService` / 启动循环里注入 `service.Leaderboard`（与 `Shop` 一致）。
- `Service`：
  - `public LeaderboardStore? Leaderboard { get; set; }`
  - 展示信息钩子：`protected virtual Task<IReadOnlyDictionary<string, LeaderboardDisplay>> ResolveLeaderboardDisplayAsync(IReadOnlyCollection<string> userIds)`，默认返回空字典。
  - 权限钩子：`protected internal virtual bool CanResetLeaderboard(string userId, string boardId) => false`。
- `Player.RegisterLeaderboardRequests(Service service)`（在 `EchoQueryServiceEntity` 里调用）注册 4 个协议。

### 4. 协议（`proto/client.proto` + `consts.Consts`）

```proto
message ClientLeaderboardSubmit       { string board_id = 1; double score = 2; }
message ClientLeaderboardSubmitResult { uint32 rank = 1; double score = 2; }

message ClientLeaderboardEntry {
  string member_id = 1;
  uint32 rank = 2;          // 1-based；0 表示不在榜
  double score = 3;
  string display_name = 4;  // 游戏钩子填充，可为空
  string avatar = 5;        // 游戏钩子填充，可为空
}
message ClientLeaderboardRange       { string board_id = 1; uint32 start = 2; uint32 end = 3; }
message ClientLeaderboardRangeResult { repeated ClientLeaderboardEntry entries = 1; uint32 total = 2; }

message ClientLeaderboardRank       { string board_id = 1; string member_id = 2; } // member_id 空 = 自己
message ClientLeaderboardRankResult { ClientLeaderboardEntry entry = 1; }

message ClientLeaderboardReset       { string board_id = 1; }
message ClientLeaderboardResetResult { }
```

`Consts` 增加：`ClientLeaderboardSubmit` / `ClientLeaderboardRange` / `ClientLeaderboardRank` / `ClientLeaderboardReset`。

### 5. 验证

- 新增 `abelkhan/tests/LeaderboardSmoke`（仿 `ShopSmoke`，可选 Redis）：提交→拉 `[0,N)`→查自己名次→重复提交更低分验证不降名次→重置→榜单为空。

### 6. 显式推迟（deferrals）

- 累加计分（ZINCRBY）模式、按周期自动重置（日/周/月）、全局榜单索引/榜单 meta（标题、图标）、
  踢出单个成员（ZREM）、admin 后台可视化（本次只做 hub 侧与 store 级 API，admin 后续可复用 `leaderboard` 工程）。

## Open items

（无 —— 产品决策已确认，设计待用户审阅批准后进入实现。）
