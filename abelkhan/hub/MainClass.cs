using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using chat;
using consts;
using Consul;
using core;
using engine;
using friend;
using Google.Protobuf;
using guild;
using quest;
using leaderboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using shop;

namespace hub;

public struct HubConfig()
{
    public string HubId { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
    public ushort Port { get; set; } = 0;
    public ushort PortHealth { get; set; } = 0;
    public string ConsulUrl { get; set; } = string.Empty;
    public string RedisUrl { get; set; } = string.Empty;
    public string RedisPwd { get; set; } = string.Empty;

    /// <summary>
    /// 商城配置。admin 的 Shop 配置必须与这里一致（KeyPrefix / 货币），
    /// 否则后台“上架”的商品游戏服看不到。
    /// </summary>
    public ShopSettings Shop { get; set; } = new();

    /// <summary>多久扫一次到期商品（毫秒），默认 5 秒。</summary>
    public int ShopSettleIntervalMs { get; set; } = 5000;

    /// <summary>每轮最多结算多少条，避免一次占用 Redis 太久。</summary>
    public int ShopSettleBatchSize { get; set; } = 200;

    /// <summary>排行榜配置。多游戏共用一个 Redis 时用 KeyPrefix 隔离。</summary>
    public LeaderboardSettings Leaderboard { get; set; } = new();

    /// <summary>
    /// 好友系统配置。KeyPrefix / PresenceTtlMs 必须与 gate 的 GateConfig.Friend 一致
    /// （gate 写 presence、hub 读，不同前缀就互相看不到）。
    /// </summary>
    public FriendSettings Friend { get; set; } = new();

    /// <summary>多久回扫一次超期的临时占位（毫秒），默认 1 秒。</summary>
    public int FriendSweepIntervalMs { get; set; } = 1000;

    /// <summary>每轮最多回收多少个超期占位，避免一次占用 Redis 太久。</summary>
    public int FriendSweepBatchSize { get; set; } = 200;

    /// <summary>
    /// 聊天配置。频道在代码里声明（<see cref="ChatSettings.Channels"/>），
    /// ZoneId / ServerId 决定「全区 / 全服」频道的作用域 id。
    /// </summary>
    public ChatSettings Chat { get; set; } = new();

    /// <summary>帮会配置（成员上限 / 默认任务等）。</summary>
    public GuildSettings Guild { get; set; } = new();

    /// <summary>任务配置（上限 / 是否进度满了自动完成）。</summary>
    public QuestSettings Quest { get; set; } = new();

    /// <summary>监控配置：/metrics 监听端口（默认关闭）、OTLP 端点、慢调用阈值。</summary>
    public MonitoringOptions Monitoring { get; set; } = new();
}

public class MainClass
{
    private RedisHandle? _redis;

    private static HubGlobalEvent? _hubGlobalEvent;
    private readonly ConcurrentDictionary<string, Service>  _services = new();
    private readonly ConcurrentDictionary<string, BaseEntity> _entities = new();
    // ReSharper disable once CollectionNeverQueried.Local
    private readonly ConcurrentDictionary<string, GateMsgHandle> _gateMsgHandles = new();
    // ReSharper disable once CollectionNeverQueried.Local
    private readonly ConcurrentDictionary<string, Client> _clients = new();
    // ReSharper disable once CollectionNeverQueried.Local
    private readonly ConcurrentDictionary<string, GateNetwork> _gates = new();
    private readonly TcpConnectService _serviceGate = new();
    private readonly TimerService _timer = new();
    private GlobalMailBox? _serviceMailBox;
    private ShopStore? _shopStore;
    private LeaderboardStore? _leaderboardStore;
    private FriendStore? _friendStore;
    private FriendService? _friendService;
    private ChatStore? _chatStore;
    private ChatService? _chatService;
    private GuildStore? _guildStore;
    private GuildService? _guildService;
    private QuestStore? _questStore;
    private QuestService? _questService;
    private MonitoringHost? _monitoring;
    private int _shopSettling;
    private int _friendSweeping;
    private Task? _tFriendMq;
    private string _hubId = string.Empty;
    
    private Task? _tWait;
    private readonly ConcurrentQueue<string> _gateWaitQueue = new();
    // 已经在 _gateWaitQueue 轮转里的 id（服务名 / entityId），避免重复入队
    private readonly ConcurrentDictionary<string, byte> _queuedIds = new();

    // ---- 顶号 / 迁移 ----
    private SessionCoordinator? _session;
    
    private bool _isRun = true;
    private ConsulClient? _consul;
    private ConsulServiceWatcher? _serviceWatcher;

    public static HubGlobalEvent? HubGlobalEvent => _hubGlobalEvent;

    // 以下是 MainClass 与游戏逻辑共享的运行时对象（同一份实例）：
    // 游戏构造 Service 需要 clients，CreateEntity 建 Player 需要 redis/clients/gates。
    // redis 在 Run(cfg) 里才创建，登录请求进来时已就绪。
    public ConcurrentDictionary<string, Client> Clients => _clients;
    public ConcurrentDictionary<string, GateNetwork> Gates => _gates;
    public ConcurrentDictionary<string, BaseEntity> Entities => _entities;
    public RedisHandle? Redis => _redis;

    public event Action<Client>? OnClientConnected;
    private void TickClients(long tick)
    {
        do
        {
            var removeList = _clients
                .Where((kv, _) => 8_000 < (tick - kv.Value.LastEventTime))
                .Select(kv => kv.Key)
                .ToArray();

            foreach (var uuid in removeList)
            {
                if (_clients.Remove(uuid, out var cli))
                {
                    OnClientConnected?.Invoke(cli);
                }
            }
        } while (false);

        core.Metrics.SetGauge("abelkhan_hub_clients", "Clients tracked by this hub", _clients.Count);

        // 给本 hub 在线玩家续期路由（TTL 到期 = 不在本 hub）
        var friendService = _friendService;
        if (friendService != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await friendService.RefreshRoutesAsync();
                    await _session!.RefreshSessionsAsync();
                }
                catch (Exception e)
                {
                    Log.Error("friend: refresh routes err:{0}", e);
                }
            });
        }

        _timer.AddTickTime(3000, TickClients);
    }

    /// <summary>
    /// 消费本 hub 的跨服指令队列（<c>hub:{hubId}:mq</c>）。
    /// 好友确认就是靠它从一个 hub 找到另一个人所在的 hub。
    /// </summary>
    private void StartFriendMq(string hubId)
    {
        var store = _friendStore;
        var friendService = _friendService;
        if (store == null || friendService == null)
        {
            return;
        }

        _tFriendMq = Task.Factory.StartNew(async () =>
        {
            while (_isRun)
            {
                try
                {
                    var commands = await store.PopHubCommandsAsync(hubId, 8);
                    if (commands.Count == 0)
                    {
                        await Task.Delay(5);
                        continue;
                    }

                    foreach (var command in commands)
                    {
                        var parser = new MessageParser<Msg>(() => new Msg());
                        var msg = parser.ParseFrom(command);
                        if (msg.PayloadCase != Msg.PayloadOneofCase.Notify)
                        {
                            continue;
                        }

                        await friendService.HandleHubCommandAsync(msg.Notify);
                    }
                }
                catch (Exception e)
                {
                    Log.Error("friend: hub mq err:{0}", e);
                    await Task.Delay(50);
                }
            }
        }, TaskCreationOptions.LongRunning).Unwrap();
    }

    /// <summary>
    /// 定时回收超期的「临时占位」（同意了好友但对方服务器一直没确认 / hub 崩溃）。
    /// 回收后会给同意方推一条超时通知。
    /// </summary>
    private void TickFriendSweep(long tick, int intervalMs, int batchSize)
    {
        var friendService = _friendService;
        if (friendService != null && Interlocked.CompareExchange(ref _friendSweeping, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await friendService.SweepReservesAsync(Math.Max(1, batchSize));
                }
                catch (Exception e)
                {
                    Log.Error("friend: sweep reserves err:{0}", e);
                }
                finally
                {
                    Interlocked.Exchange(ref _friendSweeping, 0);
                }
            });
        }

        _timer.AddTickTime(intervalMs, t => TickFriendSweep(t, intervalMs, batchSize));
    }
    
    /// <summary>
    /// 把玩家实体迁到另一个 hub（触发无关：场景切换 / 排水 / admin 手动都调它）。
    /// 六阶段时序与保序保证见 docs/session-migration.md。
    /// </summary>
    public Task<MigrationResult> MigrateAsync(string userId, string targetHubId, MigrateOptions? options = null)
    {
        var session = _session;
        if (session == null)
        {
            return Task.FromResult(new MigrationResult(false, MigrationCodes.NotFound));
        }

        return session.MigrateAsync(userId, targetHubId, options);
    }

    public void RegisterService(string serviceName, Service service)
    {
        _services[serviceName] = service;
        if (_serviceMailBox != null)
        {
            service.GlobalMailBox = _serviceMailBox;
        }

        if (_shopStore != null)
        {
            service.Shop = _shopStore;
        }

        if (_leaderboardStore != null)
        {
            service.Leaderboard = _leaderboardStore;
        }

        if (_friendService != null)
        {
            service.Friend = _friendService;
            // 展示信息 / 离线实例加载都是游戏钩子：先在第一个注册的 service 上取一次。
            // hub 通常只注册一个 service；多个时可多次覆盖，以最后一个为准。
            _friendService.DisplayResolver ??= service.ResolveFriendDisplayAsync;
            _friendService.SetOfflineLoader(service.LoadOfflinePlayerAsync);
        }

        if (_chatService != null)
        {
            service.Chat = _chatService;
            _chatService.DisplayResolver ??= service.ResolveChatDisplayAsync;
        }

        if (_questService != null)
        {
            service.Quest = _questService;
            _questService.Catalog = service.QuestCatalog;
            _questService.OnCompleted ??= service.OnQuestCompletedAsync;
            _questService.CheckCondition ??= service.CheckQuestCondition;
        }

        if (_guildService != null)
        {
            service.Guild = _guildService;
            _guildService.Catalog = service.GuildTaskCatalog;
            _guildService.DisplayResolver ??= service.ResolveGuildDisplayAsync;
            _guildService.OnTaskCompleted ??= service.OnGuildTaskCompletedAsync;
            // 帮会频道：让聊天系统从帮会系统拿作用域，而不是靠游戏重写 GetChatScope
            _chatService!.GuildScopeResolver ??= player => _guildService.ScopeOf(player.UserId);
        }
    }

    /// <summary>
    /// 客户端重连（ClientRequestReconnect）：走和登录同一条会话路径。
    /// 活着的玩家 → RebindAsync（换 clients 映射 + 重发 CreatePlayerEntity）；
    /// 不在本 hub 的 → 按 argv 重建实体。userId 直接用报文里带的那份，
    /// 不要求游戏的 PeekUserId 能解析 argv。
    /// </summary>
    // ReSharper disable once AsyncVoidMethod
    private async void OnReconnect(string userId, string gateName, string connId, byte[] argv)
    {
        try
        {
            Service? service = null;
            foreach (var s in _services.Values)
            {
                if (s.TryGetPlayer(userId) != null || s.PeekLoginUserId(argv) == userId)
                {
                    service = s;
                    break;
                }
            }

            if (service == null && _services.Count == 1)
            {
                service = _services.Values.First();
            }

            if (service == null)
            {
                Log.Error($"OnReconnect user:{userId} no service matched");
                return;
            }

            await _session!.OnLoginAsync(service, gateName, connId, argv, userId);
        }
        catch (Exception ex)
        {
            Log.Error($"OnReconnect:{ex}");
        }
    }

    // ReSharper disable once AsyncVoidMethod
    private async void OnRequestService(string serviceName, string gateName, string connId, byte[] data)
    {
        try
        {
            if (_services.TryGetValue(serviceName, out var service))
            {
                // 顶号：复用/创建 + 会话占位 + 踢旧会话，全在 coordinator 里
                await _session!.OnLoginAsync(service, gateName, connId, data);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"OnRequestService:{ex}");
        }
    }
    
    /// <summary>把一个 id（服务名或 entityId）加入 server-mq 轮转，重复调用无副作用。</summary>
    private void EnqueueMqRotation(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return;
        }

        if (_queuedIds.TryAdd(id, 0))
        {
            _gateWaitQueue.Enqueue(id);
        }
    }

    private void StartRedisMsg(string hubId)
    {
        _tWait = Task.Factory.StartNew(async () =>
        {
            var rpc = new WRpc();
            var h = new GateMsgMqHandle(rpc);
            h.OnReconnect += OnReconnect;
            h.OnRequestService += OnRequestService;

            while (_isRun)
            {
                do
                {
                    var data = await _redis?.PopList(string.Format(Consts.HubHubMq, hubId), 8)!;
                    if (data == null || data.Count == 0)
                    {
                        await Task.Delay(1);
                        break;
                    }
                    foreach (var msg in data)
                    {
                        var parser = new MessageParser<HubHubNotifyEntity>(() => new HubHubNotifyEntity());
                        var ev = parser.ParseFrom(msg);
                        // 迁移命令走 hub 级分发，其余走实体路由
                        await _session!.DispatchHubFrameAsync(ev);
                    }

                } while (false);


                if (_gateWaitQueue == null || !_gateWaitQueue.TryDequeue(out var entityId))
                {
                    await Task.Delay(1);
                    continue;
                }
                if (string.IsNullOrEmpty(entityId))
                {
                    await Task.Delay(1);
                    continue;
                }

                do
                {
                    var data = await _redis?.PopList(string.Format(Consts.EntityServerMq, entityId), 8)!;
                    if (data == null || data.Count == 0)
                    {
                        await Task.Delay(1);
                        break;
                    }

                    foreach (var msg in data)
                    {
                        rpc.OnNetworkData(msg);
                    }
                    
                } while (false);
                    
                _gateWaitQueue.Enqueue(entityId);
            }
        }, TaskCreationOptions.LongRunning).Unwrap();
    }
    
    private async Task ReportServiceConsul(HubConfig cfg)
    {
        _consul = new (c =>
        {
            c.Address = new Uri(cfg.ConsulUrl);
        });
        var registration = new AgentServiceRegistration
        {
            ID = $"{cfg.HubId}_{cfg.ServiceName}",
            Name = cfg.ServiceName,
            Address = cfg.Ip,
            Port = cfg.Port,
            Tags = ["v1", "api"],
            Check = new AgentServiceCheck
            {
                DeregisterCriticalServiceAfter = TimeSpan.FromSeconds(5),
                Interval = TimeSpan.FromSeconds(10),
                HTTP = $"http://{cfg.Ip}:{cfg.PortHealth}/health",
                Timeout = TimeSpan.FromSeconds(15)
            }
        };
        await _consul.Agent.ServiceRegister(registration);
    }

    /// <summary>
    /// 定时结算到期的一口价寄拍 / 限时拍卖。结算本身是 Lua 原子的，多 hub 同时扫也只会成功一次；
    /// 这里用 Task.Run 避免 Redis 抖动阻塞主循环。
    /// </summary>
    private void TickShop(long tick, int intervalMs, int batchSize)
    {
        var store = _shopStore;
        // 上一次结算还没跑完就跳过这一轮，避免 Redis 抖动时任务堆积
        if (store != null && Interlocked.CompareExchange(ref _shopSettling, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var settled = await store.SettleExpiredAsync(Math.Max(1, batchSize),
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    core.Metrics.SetGauge("abelkhan_shop_settle_batch", "Listings settled in last batch",
                        settled.Count);
                }
                catch (Exception e)
                {
                    Log.Error("shop settle tick error:{0}", e);
                }
                finally
                {
                    Interlocked.Exchange(ref _shopSettling, 0);
                }
            });
        }

        _timer.AddTickTime(intervalMs, t => TickShop(t, intervalMs, batchSize));
    }

    void HandleSignal(PosixSignalContext context)
    {
        context.Cancel = true;
        Stop();
    }
    
    private void Stop()
    {
        _isRun = false;
        _serviceGate.Close();
    }
    
    private async Task Run(HubConfig cfg)
    {
        try
        {
            core.Metrics.Init(cfg.Monitoring);
            ServiceHealth.OnLoop();
            Tracing.Init(cfg.Monitoring);

            _redis = new RedisHandle(cfg.RedisUrl, cfg.RedisPwd);
            _hubGlobalEvent = new HubGlobalEvent(cfg, _redis);
            _session = new SessionCoordinator(_redis, cfg.HubId, _clients, _gates, _entities,
                () => _services.Values, _hubGlobalEvent, EnqueueMqRotation);

            // 健康检查的依赖探针：Redis 能 PING 才算健康
            var redisForHealth = _redis;
            ServiceHealth.RegisterDependencies(async ct =>
            {
                await redisForHealth.Execute("health.ping", db => db.PingAsync());
                return true;
            });

            _monitoring = MonitoringHost.Start(cfg.Monitoring);

            // 全局邮件箱：所有 Service 共用一个（共享 Redis 连接），
            // 玩家通过「客户端请求领取邮件」协议按需读取
            _serviceMailBox = new GlobalMailBox(_redis, Consts.AdminMailGlobalListKey, Consts.AdminMailClaimedKey);

            // 商城：商品目录 / 寄拍 / 拍卖都存 Redis，admin 上架时写的是同一个库
            _shopStore = new ShopStore(_redis, cfg.Shop);
            Log.Info("hub: shop key prefix:{0} currency:{1}",
                cfg.Shop.KeyPrefix, cfg.Shop.CurrencyItemId);

            // 排行榜：每个榜一个 Redis ZSET
            _leaderboardStore = new LeaderboardStore(_redis, cfg.Leaderboard);
            Log.Info("hub: leaderboard key prefix:{0} maxEntries:{1}",
                cfg.Leaderboard.KeyPrefix, cfg.Leaderboard.MaxEntries);

            // 好友：关系存 Redis，跨 hub 确认走 hub:{hubId}:mq
            _hubId = cfg.HubId;
            _friendStore = new FriendStore(_redis, cfg.Friend);
            _friendService = new FriendService(_friendStore, _redis, cfg.HubId);
            Log.Info("hub: friend key prefix:{0} maxFriends:{1} hub:{2}",
                cfg.Friend.KeyPrefix, cfg.Friend.MaxFriends, cfg.HubId);

            // 帮会：数据全在 Redis（Lua 原子），跨 hub 通知按 presence 推送
            _guildStore = new GuildStore(_redis, cfg.Guild);
            _guildService = new GuildService(_guildStore, _redis)
            {
                ResolveOnlineEntityIds = async userIds =>
                {
                    var store = _friendStore;
                    var result = new Dictionary<string, string>();
                    if (store == null)
                    {
                        return result;
                    }

                    var presence = await store.GetPresenceAsync(userIds);
                    foreach (var (userId, where) in presence)
                    {
                        result[userId] = where.EntityId;
                    }

                    return result;
                },
            };
            Log.Info("hub: guild key prefix:{0} maxMembers:{1}",
                cfg.Guild.KeyPrefix, cfg.Guild.MaxMembers);

            // 任务：事件驱动，进度 / 完成条件都在 Redis
            _questStore = new QuestStore(_redis, cfg.Quest);
            _questService = new QuestService(_questStore, _redis);
            Log.Info("hub: quest key prefix:{0} autoComplete:{1}",
                cfg.Quest.KeyPrefix, cfg.Quest.AutoCompleteWhenReady);

            // 聊天：频道在代码里声明，消息走 Redis pub/sub 跨 hub 扇出
            _chatStore = new ChatStore(_redis, cfg.Chat);
            var friendStore = _friendStore;
            _chatService = new ChatService(_chatStore, _redis)
            {
                // 私聊需要知道对方在不在线（复用好友系统的 presence）
                ResolveOnlineEntityId = async userId =>
                {
                    if (friendStore == null)
                    {
                        return null;
                    }

                    var presence = await friendStore.GetPresenceAsync(new[] { userId });
                    return presence.TryGetValue(userId, out var where) ? where.EntityId : null;
                },
            };
            Log.Info("hub: chat channels:{0} zone:{1} server:{2}",
                cfg.Chat.Channels.Count, cfg.Chat.ZoneId, cfg.Chat.ServerId);

            foreach (var service in _services.Values)
            {
                service.RegisterEntityHook ??= _session!.RegisterEntity;
                service.GlobalMailBox = _serviceMailBox;
                service.Shop = _shopStore;
                service.Leaderboard = _leaderboardStore;
                service.Friend = _friendService;
                _friendService.DisplayResolver ??= service.ResolveFriendDisplayAsync;
                _friendService.SetOfflineLoader(service.LoadOfflinePlayerAsync);
                service.Chat = _chatService;
                _chatService.DisplayResolver ??= service.ResolveChatDisplayAsync;
                service.Quest = _questService;
                _questService.Catalog = service.QuestCatalog;
                _questService.OnCompleted ??= service.OnQuestCompletedAsync;
                _questService.CheckCondition ??= service.CheckQuestCondition;
                service.Guild = _guildService;
                _guildService.Catalog = service.GuildTaskCatalog;
                _guildService.DisplayResolver ??= service.ResolveGuildDisplayAsync;
                _guildService.OnTaskCompleted ??= service.OnGuildTaskCompletedAsync;
                _chatService.GuildScopeResolver ??= player => _guildService.ScopeOf(player.UserId);
            }

            // 订阅跨 hub 聊天广播：订阅回调在 Redis 接收线程上执行，派发丢给线程池
            var chatService = _chatService;
            _chatStore.Subscribe(payload => _ = Task.Run(async () =>
            {
                try
                {
                    await chatService.OnBroadcastAsync(payload);
                }
                catch (Exception e)
                {
                    Log.Error("chat: dispatch broadcast err:{0}", e);
                }
            }));

            // P0：播种服务队列。_gateWaitQueue 之前从未被播种，导致 gate 推进
            // entity_{serviceName}_server_mq 的登录/重连请求永远无人消费（OnRequestService 不触发）。
            foreach (var serviceName in _services.Keys)
            {
                EnqueueMqRotation(serviceName);
            }

            StartRedisMsg(cfg.HubId);
            
            var app = WebApplication.Create();
            app.MapGet("/health", async () =>
            {
                var (ok, detail) = await ServiceHealth.CheckAsync();
                return ok
                    ? Results.Ok(new { status = "healthy" })
                    : Results.Json(new { status = "unhealthy", detail },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
            });
            _ = app.RunAsync($"http://{cfg.Ip}:{cfg.PortHealth}");
            await ReportServiceConsul(cfg);

            _serviceGate.OnConnect += (id, network) =>
            {
                var rpc = new WRpc();
                var gate = new GateNetwork(network);
                _gates[id] = gate;
                var handle = new GateMsgHandle(rpc, gate, _entities);
                // 迁移墓碑：本 hub 没有的实体，请求转给目标 hub 而不是丢弃
                handle.OnEntityMissing = (entityId, connId, msgId, method, content) =>
                    _session!.ForwardMissingEntityAsync(entityId, connId, msgId, method, content);
                // gate 剔除连接时会发 ClientDisconnect：转发给好友系统做下线推送
                handle.OnDisconnect += disconnect =>
                {
                    var friendService = _friendService;
                    var chat = _chatService;
                    var guild = _guildService;
                    var quest = _questService;
                    if (string.IsNullOrEmpty(disconnect.UserId))
                    {
                        return;
                    }

                    // 旧连接迟到的下线通知不能把已经重连（或顶号）到新连接的人当成下线：
                    // clients 里该 userId 的 connId 已经换成新的，就把这条过期事件丢掉
                    if (_clients.TryGetValue(disconnect.UserId, out var current) &&
                        !string.IsNullOrEmpty(disconnect.ConnId) &&
                        current.ConnId != disconnect.ConnId)
                    {
                        return;
                    }

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (friendService != null)
                            {
                                await friendService.OnOfflineAsync(disconnect.UserId);
                            }

                            if (chat != null)
                            {
                                await chat.OnOfflineAsync(disconnect.UserId);
                            }

                            if (guild != null)
                            {
                                await guild.OnOfflineAsync(disconnect.UserId);
                            }

                            if (quest != null)
                            {
                                await quest.OnOfflineAsync(disconnect.UserId);
                            }
                        }
                        catch (Exception e)
                        {
                            Log.Error("offline user:{0} err:{1}", disconnect.UserId, e);
                        }
                    });
                };
                _gateMsgHandles[id] = handle;
                network.OnReceive(rpc.OnNetworkData);
            };
                
            _serviceWatcher = new(_consul!);
            _serviceWatcher.OnNewService += (string serviceName, string id, string ip, ushort port) =>
            {
                if (serviceName.Equals("gate", StringComparison.OrdinalIgnoreCase))
                {
                    _serviceGate.Connect(id, IPAddress.Parse(ip), port);
                }
            };
            using var cts = new CancellationTokenSource();
            var stoppingToken = cts.Token;
            _ = _serviceWatcher.ExecuteAsync(stoppingToken);

            _timer.AddTickTime(3000, TickClients);
            _timer.AddTickTime(Math.Max(1000, cfg.ShopSettleIntervalMs),
                tick => TickShop(tick, Math.Max(1000, cfg.ShopSettleIntervalMs), cfg.ShopSettleBatchSize));
            _timer.AddTickTime(Math.Max(200, cfg.FriendSweepIntervalMs),
                tick => TickFriendSweep(tick, Math.Max(200, cfg.FriendSweepIntervalMs), cfg.FriendSweepBatchSize));
            StartFriendMq(cfg.HubId);
            while (_isRun)
            {
                ServiceHealth.OnLoop();
                var begin = TimerService.Tick;
                _timer.Poll();
                var detail = TimerService.Tick - begin;
                if (detail < 16)
                {
                    // ReSharper disable once MethodSupportsCancellation
                    await Task.Delay((int)(16 - detail));
                }
            }
            
            await cts.CancelAsync();
            await _tWait!;
            if (_monitoring != null)
            {
                await _monitoring.StopAsync();
            }

            Tracing.Shutdown();
            if (_tFriendMq != null)
            {
                await _tFriendMq;
            }
        }
        catch (Exception ex)
        {
            Log.Error("hub Main run error:{0}", ex);
        }
    }

    void UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as System.Exception;
        Log.Error($"not handle exception:{ex}");
    }
    
    public void RunMain(string[] args)
    {
        FileStream fs = File.OpenRead(args[0]);
        byte[] data = new byte[fs.Length];
        int offset = 0;
        int remaining = data.Length;
        while (remaining > 0)
        {
            int read = fs.Read(data, offset, remaining);
            if (read <= 0)
            {
                throw new EndOfStreamException($"file read at:{read} failed");
            }
            remaining -= read;
            offset += read;
        }
        var cfg = Newtonsoft.Json.JsonConvert.DeserializeObject<HubConfig>(System.Text.Encoding.Default.GetString(data));

        AppDomain.CurrentDomain.UnhandledException += UnhandledException;
        
        using var sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, HandleSignal);
        using var sigIntReg = PosixSignalRegistration.Create(PosixSignal.SIGINT, HandleSignal);
        Run(cfg).Wait();
    }
}