using Abelkhan.Stride.Client;

// 无显示环境（CI / 沙箱）里跑同一套 stride 客户端逻辑：
//   登录 → 拉协议数据（频道/任务/好友/背包/邮件）→ 频道发言并等广播
//   → 用 ClientRequestReconnect 重连接回同一玩家实体 → 再来一遍；任何一项失败退出码非 0。
//
// 用法与 Stride Windows 启动器一致（默认指向 FullStackTest 服务端）：
//   dotnet run --project stride/Abelkhan.Stride.Headless -- --user=u1 --channel=world
//   ABLEKHAN_WSS=wss://127.0.0.1:9102/ ABLEKHAN_SERVICE=logic ABELKHAN_USER=u1

client.Log.LogMode = client.Log.EmLogMode.Info;

var options = AbelkhanClientCli.FromArgsAndEnv(args);
Console.WriteLine($"[headless] wss={options.Wss} service='{options.ServiceName}' user='{options.UserId}' channel='{options.ChatChannel}'");

var failed = 0;

// 第一次：正常登录（ClientRequestService，argv = UTF-8 userId）
failed += await RunSessionAsync(options, reconnect: false);

// 世界频道 3s 冷却：重连紧跟登录，等冷却过了再发第二条
await Task.Delay(3200);

// 第二次：用 ClientRequestReconnect(userId, argv) 接回服务端已有的玩家实体（顶号/重连路径）
failed += await RunSessionAsync(options, reconnect: true);

Console.WriteLine(failed == 0 ? "[headless] PASS" : $"[headless] FAIL ({failed})");
return failed == 0 ? 0 : 1;

static async Task<int> RunSessionAsync(AbelkhanClientOptions options, bool reconnect)
{
    var tag = reconnect ? "reconnect" : "login";
    var client = new AbelkhanGameClient(options);
    client.Status += line => Console.WriteLine($"[{tag}] {line}");

    var failed = 0;
    try
    {
        if (!await client.ConnectAsync(reconnect))
        {
            Console.WriteLine($"[{tag}] FAIL 连接失败");
            return 1;
        }

        var player = await client.WaitPlayerAsync(TimeSpan.FromSeconds(10));
        failed += CountFailed(await client.AfterLoginAsync(player));

        var chat = await client.ChatRoundTripAsync(player, options.ChatChannel,
            $"hello from stride headless ({tag})", TimeSpan.FromSeconds(5));
        failed += chat.Ok ? 0 : 1;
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

static int CountFailed(IEnumerable<ProtocolCheck> checks)
{
    var failed = 0;
    foreach (var check in checks)
    {
        if (!check.Ok)
        {
            failed++;
        }
    }

    return failed;
}
