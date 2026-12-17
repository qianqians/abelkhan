using System.Collections.Concurrent;
using System.Text;
using chat;
using core;
using friend;
using guild;
using hub;
using hub.inventory;
using leaderboard;
using MongoDB.Bson;
using quest;
using engine;

namespace FullStackTest.Logic;

/// <summary>
/// 测试工程的 logic 服务（<c>hub.Service</c> 的具体实现）。
///
/// 登录约定：登录参数 argv = UTF-8 的 userId 字符串。
///   - 客户端发送 ClientRequestService("logic", argv) / ClientRequestReconnect(userId, argv) 触发登录；
///   - gate 在 WS accept 时自动推一条不带 argv 的 GateForwardClientRequestService，
///     这条空 argv 请求不创建实体（见 <see cref="EchoQueryServiceEntity"/>）。
///
/// 框架在 <c>Service.EchoQueryServiceEntity</c> 里会自动注册背包/邮件/商城/排行榜/好友/聊天/帮会/任务协议，
/// 这里只提供游戏侧的钩子（建档、展示信息、示例目录、发奖日志）。
/// </summary>
public sealed class GameService : Service
{
    /// <summary>玩家存档快照（没有 Mongo；Save/LoadOfflinePlayerAsync 都走它）。</summary>
    internal static readonly ConcurrentDictionary<string, BsonDocument> Snapshots = new();

    private readonly MainClass _main;

    public GameService(MainClass main) : base(main.Clients)
    {
        _main = main;
        ItemCatalog = BuildItemCatalog();
        BagCapacity = 100;
        QuestCatalog = BuildQuestCatalog();
        GuildTaskCatalog = BuildGuildTaskCatalog();
    }

    // ---------------- 登录 / 建档 ----------------

    /// <summary>登录参数（argv）= UTF-8 userId；空 argv 返回 null。</summary>
    protected override string? PeekUserId(byte[] info) => ParseUserId(info);

    private static string? ParseUserId(byte[] info)
    {
        if (info.Length == 0)
        {
            return null;
        }

        var userId = Encoding.UTF8.GetString(info).Trim();
        return userId.Length == 0 ? null : userId;
    }

    protected override Player CreateEntity(string gateName, string cliConnId, byte[] info)
    {
        var userId = ParseUserId(info)
            ?? throw new InvalidOperationException("login argv 缺少 userId（约定为 UTF-8 的 userId）");

        var player = new GamePlayer("player-" + userId, GamePlayer.EntityTypeName, userId,
            _main.Redis!, _main.Clients, _main.Gates);

        // 读档：等价于正式游戏从 Mongo 载入玩家文档
        if (Snapshots.TryGetValue(userId, out var doc))
        {
            RestoreFromSnapshot(player, doc);
        }

        Log.Info($"logic: create player user:{userId} entity:{player.EntityId} gate:{gateName} conn:{cliConnId}");
        return player;
    }

    /// <summary>
    /// gate 在 WS accept 时会自动推一条不带 argv 的 GateForwardClientRequestService（EnterService 登录）。
    /// 本工程的身份来自客户端 ClientRequestService 的 argv，空 argv 的自动登录直接忽略：
    /// 返回 null，SessionCoordinator 会跳过创建（不建占位实体、也不推 CreatePlayerEntity）。
    /// </summary>
    public override async Task<Player> EchoQueryServiceEntity(string gateName, string cliConnId, byte[] info)
    {
        if (info.Length == 0)
        {
            Log.Info($"logic: ignore empty-argv login gate:{gateName} conn:{cliConnId}");
            return null!;
        }

        return await base.EchoQueryServiceEntity(gateName, cliConnId, info);
    }

    /// <summary>迁移重建：从内存快照建一个无连接实体（与登录读档一致）。</summary>
    protected override Task<Player?> LoadOfflinePlayerAsync(string userId)
    {
        if (!Snapshots.TryGetValue(userId, out var doc))
        {
            return Task.FromResult<Player?>(null);
        }

        var player = new GamePlayer("player-" + userId, GamePlayer.EntityTypeName, userId,
            _main.Redis!, _main.Clients, _main.Gates);
        RestoreFromSnapshot(player, doc);
        return Task.FromResult<Player?>(player);
    }

    private static void RestoreFromSnapshot(GamePlayer player, BsonDocument doc)
    {
        if (doc.TryGetValue("Nickname", out var nickname) && nickname.IsString)
        {
            player.Nickname = nickname.AsString;
        }

        if (doc.TryGetValue("Level", out var level) && level.IsNumeric)
        {
            player.Level = level.ToInt32();
        }
    }

    // ---------------- 框架钩子 ----------------

    protected override (int Level, int CreateDays)? GetMailCondition(string userId)
    {
        var level = TryGetPlayer(userId) is GamePlayer p ? p.Level : 1;
        return (level, 0);
    }

    protected override Task<IReadOnlyDictionary<string, LeaderboardDisplay>> ResolveLeaderboardDisplayAsync(
        IReadOnlyCollection<string> userIds) =>
        Task.FromResult(BuildDisplay(userIds, (_, name) => new LeaderboardDisplay(name)));

    protected override Task<IReadOnlyDictionary<string, FriendDisplay>> ResolveFriendDisplayAsync(
        IReadOnlyCollection<string> userIds) =>
        Task.FromResult(BuildDisplay(userIds, (_, name) => new FriendDisplay(name)));

    protected override Task<IReadOnlyDictionary<string, ChatDisplay>> ResolveChatDisplayAsync(
        IReadOnlyCollection<string> userIds) =>
        Task.FromResult(BuildDisplay(userIds, (_, name) => new ChatDisplay(name)));

    protected override Task<IReadOnlyDictionary<string, GuildDisplay>> ResolveGuildDisplayAsync(
        IReadOnlyCollection<string> userIds) =>
        Task.FromResult(BuildDisplay(userIds, (_, name) => new GuildDisplay(name)));

    private static IReadOnlyDictionary<string, T> BuildDisplay<T>(IReadOnlyCollection<string> userIds,
        Func<string, string, T> factory)
    {
        var result = new Dictionary<string, T>(userIds.Count);
        foreach (var userId in userIds)
        {
            result[userId] = factory(userId, DisplayNameOf(userId));
        }

        return result;
    }

    private static string DisplayNameOf(string userId) =>
        Snapshots.TryGetValue(userId, out var doc) &&
        doc.TryGetValue("Nickname", out var nickname) && nickname.IsString && nickname.AsString.Length > 0
            ? nickname.AsString
            : userId;

    protected override Task<Result<string, string>> UseBagItemAsync(Player player, IItem item, long count)
    {
        if (item.ItemId != "potion")
        {
            return Task.FromResult(Result<string, string>.Err("该物品不能使用"));
        }

        var used = player.Bag.Consume(item.ItemId, count);
        return Task.FromResult(used.Failed
            ? Result<string, string>.Err(used.Message)
            : Result<string, string>.Ok($"恢复了 {count} 点生命"));
    }

    protected override Task OnQuestCompletedAsync(QuestCompletion completion)
    {
        Log.Info($"logic: quest completed user:{completion.UserId} quest:{completion.QuestId} reward:{completion.RewardKey}");
        return Task.CompletedTask;
    }

    protected override Task OnGuildTaskCompletedAsync(GuildTaskCompletion completion)
    {
        Log.Info($"logic: guild task completed guild:{completion.GuildId} task:{completion.Definition.TaskId} " +
                 $"member:{completion.MemberId} reward:{completion.Definition.RewardKey}");
        return Task.CompletedTask;
    }

    // ---------------- 示例配置目录 ----------------

    private static ItemCatalog BuildItemCatalog()
    {
        var catalog = new ItemCatalog();
        catalog.Register(new ItemDefinition("gold", 999_999_999));
        catalog.Register(new ItemDefinition("diamond", 999_999_999));
        catalog.Register(new ItemDefinition("potion", 99));
        return catalog;
    }

    private static QuestCatalog BuildQuestCatalog()
    {
        var catalog = new QuestCatalog();
        catalog.Register(new QuestDefinition(
            QuestId: "q1",
            Title: "新人试炼",
            Description: "在世界频道说一句话",
            AutoAccept: true,
            ProgressConditions: [new QuestCondition("chat", "world", QuestConditionMode.Count, 1)],
            RewardKey: "gold:100"));
        return catalog;
    }

    private static GuildTaskCatalog BuildGuildTaskCatalog()
    {
        var catalog = new GuildTaskCatalog();
        catalog.Register(new GuildTaskDefinition(
            TaskId: "guild-daily",
            Title: "帮会日常",
            Description: "成员在世界频道累计发言 10 次",
            Target: 10,
            PerMember: false,
            RewardKey: "guild:exp:100"));
        return catalog;
    }
}
