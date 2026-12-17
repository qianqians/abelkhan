using System.Collections.Concurrent;
using core;
using hub;
using MongoDB.Bson;

namespace FullStackTest.Logic;

/// <summary>
/// 测试工程的玩家实体（<c>hub.Player</c> 的具体实现）。
///
/// 数据很少：昵称 / 等级。存档不接 Mongo（测试环境没有 mongod），
/// <see cref="Save"/> 写成 <see cref="GameService.Snapshots"/> 里的内存快照，
/// 迁移重建时由 <see cref="GameService.LoadOfflinePlayerAsync"/> 从快照恢复。
/// </summary>
public sealed class GamePlayer : Player
{
    public const string EntityTypeName = "player";

    public string Nickname { get; set; }

    public int Level { get; set; } = 1;

    public GamePlayer(string entityId, string entityType, string userId, RedisHandle redis,
        ConcurrentDictionary<string, Client> clients, ConcurrentDictionary<string, GateNetwork> gates)
        // 测试工程不用 Mongo：Save 已覆写，基类的 mongo 参数传 null 即可
        : base(entityId, entityType, userId, redis, null!, clients, gates)
    {
        Nickname = userId;
    }

    protected override string MongoDbName() => "fullstack_test";

    protected override string MongoCollectionName() => "player";

    public override BsonDocument FullInfo() => new()
    {
        { "EntityId", EntityId },
        { "UserId", UserId },
        { "Nickname", Nickname },
        { "Level", Level },
    };

    /// <summary>随 CreatePlayerEntity 下发给客户端的实体数据（BaseEntity 会 ToBson 后塞进 argv）。</summary>
    public override BsonDocument ClientInfo() => new()
    {
        { "UserId", UserId },
        { "Nickname", Nickname },
        { "Level", Level },
    };

    /// <summary>没有 Mongo：存档写成进程内快照。</summary>
    public override void Save()
    {
        GameService.Snapshots[UserId] = FullInfo();
    }
}
