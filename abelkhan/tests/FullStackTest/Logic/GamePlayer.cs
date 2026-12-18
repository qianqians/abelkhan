using System.Collections.Concurrent;
using consts;
using core;
using engine;
using hub;
using MongoDB.Bson;

namespace FullStackTest.Logic;

/// <summary>
/// 测试工程的玩家实体（<c>hub.Player</c> 的具体实现）。
///
/// 数据很少：昵称 / 等级。存档不接 Mongo（测试环境没有 mongod），
/// <see cref="Save"/> 写成 Redis 字符串（<c>fullstack:player:{userId}</c>，BSON → JSON），
/// 登录 / 跨 hub 顶号 / 迁移重建时由 <see cref="GameService"/> 从同一份存档读回来。
/// </summary>
public sealed class GamePlayer : Player
{
    public const string EntityTypeName = "player";

    private readonly RedisHandle _redis;

    public string Nickname { get; set; }

    public int Level { get; set; } = 1;

    public GamePlayer(string entityId, string entityType, string userId, RedisHandle redis,
        ConcurrentDictionary<string, Client> clients, ConcurrentDictionary<string, GateNetwork> gates)
        // 测试工程不用 Mongo：Save 已覆写，基类的 mongo 参数传 null 即可
        : base(entityId, entityType, userId, redis, null!, clients, gates)
    {
        _redis = redis;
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

    /// <summary>
    /// 存档写 Redis。必须同步写完再返回：迁移流程在 <c>player.Save()</c> 之后立刻向目标 hub 发
    /// <c>HubMigrateRequest</c>，目标 hub 马上就要读档；异步写（async void）会有读不到新档的竞态。
    /// </summary>
    public override void Save()
    {
        try
        {
            var ok = _redis.SetStrData(GameService.SnapshotKey(UserId), FullInfo().ToJson(), 0)
                .GetAwaiter().GetResult();
            if (!ok)
            {
                Log.Error($"logic: save player user:{UserId} failed");
            }
        }
        catch (Exception e)
        {
            Log.Error($"logic: save player user:{UserId} err:{e.Message}");
        }
    }

    /// <summary>
    /// 注册全栈测试用的后台协议（proto/fullstack_test.proto）：
    /// 查当前实体所在节点 / 改存档字段 / 触发迁移。新登录与迁移重建的实体都要挂上。
    /// </summary>
    public void RegisterTestAdminRequests(MainClass main, string hubId)
    {
        RegisterRequest<TestAdminWhoAmI, TestAdminWhoAmIResult>(Consts.FullstackTestWhoAmI, _ =>
            Result<TestAdminWhoAmIResult, string>.Ok(new TestAdminWhoAmIResult
            {
                HubId = hubId,
                EntityId = EntityId,
                UserId = UserId,
                Nickname = Nickname,
                Level = Level,
            }));

        RegisterRequest<TestAdminSetLevel, TestAdminSetLevelResult>(Consts.FullstackTestSetLevel, req =>
        {
            Level = req.Level;
            // 立刻落 Redis：后面的跨 hub 顶号 / 迁移要从存档里读到这个等级
            Save();
            return Result<TestAdminSetLevelResult, string>.Ok(new TestAdminSetLevelResult { Level = Level });
        });

        RegisterRequest<TestAdminMigrate, TestAdminMigrateResult>(Consts.FullstackTestMigrate, req =>
        {
            var target = req.TargetHubId;
            if (string.IsNullOrWhiteSpace(target))
            {
                return Result<TestAdminMigrateResult, string>.Err("target_hub_id 不能为空");
            }

            // 迁移必须排到「当前请求处理完（响应已发出）之后」的 actor job 里再异步启动：
            // MigrateAsync 内部会 PostTask 一个 fence job 并等它跑完；如果在当前 job 里直接 await，
            // fence 会排在这个 job 后面永远轮不到 → fence_timeout。
            PostTask(() =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var result = await main.MigrateAsync(UserId, target);
                        Log.Info($"logic: migrate user:{UserId} -> {target} ok:{result.Ok} " +
                                 $"code:{result.Code} elapsed:{result.ElapsedMs}ms");
                    }
                    catch (Exception e)
                    {
                        Log.Error($"logic: migrate user:{UserId} -> {target} err:{e}");
                    }
                });
            });

            return Result<TestAdminMigrateResult, string>.Ok(new TestAdminMigrateResult
            {
                Accepted = true,
                TargetHubId = target,
            });
        });
    }
}
