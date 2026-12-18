using Abelkhan.Stride.Client;

// 无显示环境（CI / 沙箱）里跑同一套 stride 客户端逻辑，对 FullStackTest 的双 logic 节点做端到端测试。
//
//   --scenario=smoke           登录 → 协议冒烟 → 发言广播 → ClientRequestReconnect 重连 → 再冒烟
//   --scenario=takeover-same   同 hub 顶号：同一账号两次登录都在 logic-1 → 旧客户端被踢，新客户端复用实体
//   --scenario=takeover-cross  跨 hub 顶号：logic-1 登录 → logic-2(service2) 登录 → 旧客户端被踢，新 hub 读到 Redis 存档
//   --scenario=migrate         logic-1 登录 → set_level → 迁移到 logic-2 → 等实体刷新 → WhoAmI 确认节点与存档
//   --scenario=all             依次跑上面四个场景（每个场景用独立 userId 避免互相干扰）
// 缺省 smoke。任何断言失败退出码非 0。
//
// 用法（默认指向 FullStackTest 服务端：wss://127.0.0.1:9102/，service=logic，service2=logic2）：
//   dotnet run --project stride/Abelkhan.Stride.Headless -- --scenario=all
//   ABLEKHAN_WSS=wss://127.0.0.1:9102/ ABLEKHAN_SERVICE=logic ABLEKHAN_USER=u1

client.Log.LogMode = client.Log.EmLogMode.Info;

var options = AbelkhanClientCli.FromArgsAndEnv(args);
var scenario = (ArgValue(args, "scenario") ?? Environment.GetEnvironmentVariable("ABLEKHAN_SCENARIO") ?? "smoke")
    .Trim().ToLowerInvariant();

Console.WriteLine($"[headless] scenario={scenario} wss={options.Wss} service='{options.ServiceName}' " +
                  $"service2='{options.SecondServiceName}' user='{options.UserId}' channel='{options.ChatChannel}'");

var failed = 0;
switch (scenario)
{
    case "smoke":
        failed = await SmokeAsync(options, options.UserId);
        break;
    case "takeover-same":
        failed = await TakeoverSameHubAsync(options, options.UserId);
        break;
    case "takeover-cross":
        failed = await TakeoverCrossHubAsync(options, options.UserId);
        break;
    case "migrate":
        failed = await MigrateScenarioAsync(options, options.UserId);
        break;
    case "all":
        // 每个场景用独立 userId：避免存档 / 会话 / 频道冷却互相干扰
        failed += await SmokeAsync(options, options.UserId);
        failed += await TakeoverSameHubAsync(options, options.UserId + "-same");
        failed += await TakeoverCrossHubAsync(options, options.UserId + "-cross");
        failed += await MigrateScenarioAsync(options, options.UserId + "-mig");
        break;
    default:
        Console.WriteLine($"[headless] 未知 scenario:{scenario}（可选 smoke | takeover-same | takeover-cross | migrate | all）");
        failed = 1;
        break;
}

Console.WriteLine(failed == 0 ? "[headless] PASS" : $"[headless] FAIL ({failed})");
return failed == 0 ? 0 : 1;

static string? ArgValue(string[] argv, string name)
{
    var prefix = "--" + name + "=";
    return argv.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
}

static AbelkhanClientOptions ForUser(AbelkhanClientOptions o, string userId) => new()
{
    Wss = o.Wss,
    ServiceName = o.ServiceName,
    SecondServiceName = o.SecondServiceName,
    PrimaryHubId = o.PrimaryHubId,
    SecondHubId = o.SecondHubId,
    UserId = userId,
    Argv = o.Argv,
    IgnoreCertificate = o.IgnoreCertificate,
    ChatChannel = o.ChatChannel,
    AutoChatIntervalSeconds = o.AutoChatIntervalSeconds,
    AutoReconnect = o.AutoReconnect,
    RequestTimeoutMs = o.RequestTimeoutMs,
    MinVersion = o.MinVersion,
    MaxVersion = o.MaxVersion,
};

static AbelkhanGameClient NewClient(AbelkhanClientOptions options, string tag)
{
    var client = new AbelkhanGameClient(options);
    client.Status += line => Console.WriteLine($"[{tag}] {line}");
    return client;
}

static int Expect(bool ok, string name)
{
    Console.WriteLine($"[check] {(ok ? "ok  " : "FAIL")} {name}");
    return ok ? 0 : 1;
}

static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        if (condition())
        {
            return true;
        }

        await Task.Delay(50);
    }

    return condition();
}

static async Task<int> LoginAndProtocolsAsync(AbelkhanClientOptions options, bool reconnect, string tag)
{
    var client = NewClient(options, tag);
    var failed = 0;
    try
    {
        if (!await client.ConnectAsync(reconnect))
        {
            Console.WriteLine($"[{tag}] FAIL 连接失败");
            return 1;
        }

        var player = await client.WaitPlayerAsync(TimeSpan.FromSeconds(10));
        foreach (var check in await client.AfterLoginAsync(player))
        {
            if (!check.Ok)
            {
                failed++;
            }
        }

        var chat = await client.ChatRoundTripAsync(player, options.ChatChannel,
            $"hello from stride headless ({tag})", TimeSpan.FromSeconds(5));
        if (!chat.Ok)
        {
            failed++;
        }
    }
    catch (Exception e)
    {
        Console.WriteLine($"[{tag}] FAIL {e.Message}");
        failed++;
    }
    finally
    {
        await client.CloseAsync();
    }

    return failed;
}

static async Task<int> SmokeAsync(AbelkhanClientOptions baseOptions, string userId)
{
    var options = ForUser(baseOptions, userId);
    var failed = 0;

    // 第一次：正常登录（ClientRequestService，argv = UTF-8 userId）
    failed += await LoginAndProtocolsAsync(options, reconnect: false, tag: "login");

    // 世界频道 3s 冷却：重连紧跟登录，等冷却过了再发第二条
    await Task.Delay(3200);

    // 第二次：用 ClientRequestReconnect(userId, argv) 接回服务端已有的玩家实体（顶号/重连路径）
    failed += await LoginAndProtocolsAsync(options, reconnect: true, tag: "reconnect");
    return failed;
}

static async Task<int> TakeoverSameHubAsync(AbelkhanClientOptions baseOptions, string userId)
{
    var options = ForUser(baseOptions, userId);
    var failed = 0;
    var c1 = NewClient(options, "c1");
    try
    {
        if (!await c1.ConnectAsync())
        {
            Console.WriteLine("[c1] FAIL 连接失败");
            return 1;
        }

        var p1 = await c1.WaitPlayerAsync(TimeSpan.FromSeconds(10));
        var who1 = await c1.WhoAmIAsync(p1);
        Console.WriteLine($"[c1] whoami hub={who1.HubId} entity={who1.EntityId} level={who1.Level}");
        failed += Expect(who1.HubId == options.PrimaryHubId, $"c1 登录到 {options.PrimaryHubId}（实际 {who1.HubId}）");
        failed += Expect(await c1.SetLevelAsync(p1, 3), "c1 set_level 3");

        var c2 = NewClient(options, "c2");
        try
        {
            if (!await c2.ConnectAsync())
            {
                Console.WriteLine("[c2] FAIL 连接失败");
                return 1;
            }

            var p2 = await c2.WaitPlayerAsync(TimeSpan.FromSeconds(10));
            var kicked = await WaitUntilAsync(() => c1.Kicked, TimeSpan.FromSeconds(5));
            failed += Expect(kicked, "旧客户端 c1 收到 KickOff（Kicked=true）");

            var who2 = await c2.WhoAmIAsync(p2);
            Console.WriteLine($"[c2] whoami hub={who2.HubId} entity={who2.EntityId} level={who2.Level}");
            failed += Expect(who2.HubId == options.PrimaryHubId,
                $"同 hub 顶号后仍在 {options.PrimaryHubId}（实际 {who2.HubId}）");
            failed += Expect(who2.EntityId == who1.EntityId, $"同 hub 顶号复用同一实体（{who1.EntityId}）");
            failed += Expect(who2.Level == 3, $"同 hub 顶号保留内存状态 level=3（实际 {who2.Level}）");

            var chat = await c2.ChatRoundTripAsync(p2, options.ChatChannel,
                "hello after same-hub takeover", TimeSpan.FromSeconds(5));
            failed += chat.Ok ? 0 : 1;
        }
        finally
        {
            await c2.CloseAsync();
        }
    }
    catch (Exception e)
    {
        Console.WriteLine($"[takeover-same] FAIL {e.Message}");
        failed++;
    }
    finally
    {
        await c1.CloseAsync();
    }

    return failed;
}

static async Task<int> TakeoverCrossHubAsync(AbelkhanClientOptions baseOptions, string userId)
{
    var options = ForUser(baseOptions, userId);
    var failed = 0;
    var c1 = NewClient(options, "c1");
    try
    {
        if (!await c1.ConnectAsync())
        {
            Console.WriteLine("[c1] FAIL 连接失败");
            return 1;
        }

        var p1 = await c1.WaitPlayerAsync(TimeSpan.FromSeconds(10));
        var who1 = await c1.WhoAmIAsync(p1);
        Console.WriteLine($"[c1] whoami hub={who1.HubId} entity={who1.EntityId} level={who1.Level}");
        failed += Expect(who1.HubId == options.PrimaryHubId, $"c1 登录到 {options.PrimaryHubId}（实际 {who1.HubId}）");
        failed += Expect(await c1.SetLevelAsync(p1, 7), "c1 set_level 7（落 Redis 存档）");

        var c2 = NewClient(options, "c2");
        try
        {
            // 第二个连接用 service2（logic2）定向到 logic-2，同一账号 → 跨 hub 顶号
            if (!await c2.ConnectAsync(service: options.SecondServiceName))
            {
                Console.WriteLine("[c2] FAIL 连接失败");
                return 1;
            }

            var p2 = await c2.WaitPlayerAsync(TimeSpan.FromSeconds(10));
            var kicked = await WaitUntilAsync(() => c1.Kicked, TimeSpan.FromSeconds(5));
            failed += Expect(kicked, "旧客户端 c1（logic-1）被跨 hub 顶号踢下线");

            var who2 = await c2.WhoAmIAsync(p2);
            Console.WriteLine($"[c2] whoami hub={who2.HubId} entity={who2.EntityId} level={who2.Level}");
            failed += Expect(who2.HubId == options.SecondHubId, $"新连接落在 {options.SecondHubId}（实际 {who2.HubId}）");
            failed += Expect(who2.EntityId == who1.EntityId, $"同一 userId 的实体 id 一致（{who2.EntityId}）");
            failed += Expect(who2.Level == 7, $"新 hub 从 Redis 存档读到 level=7（实际 {who2.Level}）");

            var chat = await c2.ChatRoundTripAsync(p2, options.ChatChannel,
                "hello after cross-hub takeover", TimeSpan.FromSeconds(5));
            failed += chat.Ok ? 0 : 1;
        }
        finally
        {
            await c2.CloseAsync();
        }
    }
    catch (Exception e)
    {
        Console.WriteLine($"[takeover-cross] FAIL {e.Message}");
        failed++;
    }
    finally
    {
        await c1.CloseAsync();
    }

    return failed;
}

static async Task<int> MigrateScenarioAsync(AbelkhanClientOptions baseOptions, string userId)
{
    var options = ForUser(baseOptions, userId);
    var failed = 0;
    var client = NewClient(options, "mig");
    try
    {
        if (!await client.ConnectAsync())
        {
            Console.WriteLine("[mig] FAIL 连接失败");
            return 1;
        }

        var player = await client.WaitPlayerAsync(TimeSpan.FromSeconds(10));
        var who1 = await client.WhoAmIAsync(player);
        Console.WriteLine($"[mig] before: hub={who1.HubId} entity={who1.EntityId} level={who1.Level}");
        failed += Expect(who1.HubId == options.PrimaryHubId, $"迁移前在 {options.PrimaryHubId}（实际 {who1.HubId}）");
        failed += Expect(await client.SetLevelAsync(player, 42), "set_level 42");

        var refreshed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRefresh(GamePlayer p) => refreshed.TrySetResult(true);
        player.Refreshed += OnRefresh;
        try
        {
            await client.MigrateAsync(player, options.SecondHubId);

            // 迁移完成时 gate 被 re-point：新 hub 重发 CreatePlayerEntity，客户端本地已有同 entityId → OnRefresh
            var finished = await Task.WhenAny(refreshed.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            failed += Expect(finished == refreshed.Task && refreshed.Task.IsCompletedSuccessfully,
                "等 gate re-point 触发的实体刷新（CreatePlayerEntity → OnRefresh）");

            WhoAmIInfo? who2 = null;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var w = await client.WhoAmIAsync(player);
                    if (w.HubId == options.SecondHubId)
                    {
                        who2 = w;
                        break;
                    }
                }
                catch (Exception)
                {
                    // 迁移窗口内请求可能被丢弃/超时，重试
                }

                await Task.Delay(200);
            }

            failed += Expect(who2 != null, $"迁移后 who_am_i 落到 {options.SecondHubId}");
            if (who2 != null)
            {
                Console.WriteLine($"[mig] after: hub={who2.HubId} entity={who2.EntityId} level={who2.Level}");
                failed += Expect(who2.EntityId == who1.EntityId, $"迁移保留 entityId（{who1.EntityId}）");
                failed += Expect(who2.Level == 42, $"存档随实体迁移：level=42（实际 {who2.Level}）");
            }

            failed += Expect(!client.Kicked, "迁移不踢原连接（客户端无感）");
        }
        finally
        {
            player.Refreshed -= OnRefresh;
        }

        var chat = await client.ChatRoundTripAsync(player, options.ChatChannel,
            "hello after migrate", TimeSpan.FromSeconds(5));
        failed += chat.Ok ? 0 : 1;
    }
    catch (Exception e)
    {
        Console.WriteLine($"[mig] FAIL {e.Message}");
        failed++;
    }
    finally
    {
        await client.CloseAsync();
    }

    return failed;
}
