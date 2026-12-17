using client;
using engine;

namespace Abelkhan.Stride.Client;

/// <summary>一条协议冒烟检查的结果（Headless 用它算退出码，Stride 用它打状态行）。</summary>
public sealed record ProtocolCheck(string Name, bool Ok, string Detail);

/// <summary>
/// 引擎无关的客户端会话：封装 <see cref="client.Client"/> 的连接 / 登录 / 重连，
/// 以及登录后的协议冒烟（频道 / 发言广播 / 任务 / 好友 / 背包 / 邮件）。
///
/// Stride 的 <c>AbelkhanClientSystem</c> 与无显示环境的 <c>Abelkhan.Stride.Headless</c>
/// 共用这一份逻辑；需要主线程桥时把 <c>postToMainThread</c> 传进来（ClientConfig.PostToMainThread）。
/// </summary>
public sealed class AbelkhanGameClient
{
    private readonly AbelkhanClientOptions _options;
    private readonly Action<Action>? _postToMainThread;
    private readonly GameClientService _service;
    private readonly TaskCompletionSource<GamePlayer> _playerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private client.Client? _session;
    private GamePlayer? _player;
    private int _connectStarted;

    public AbelkhanGameClient(AbelkhanClientOptions options, Action<Action>? postToMainThread = null)
    {
        _options = options;
        _postToMainThread = postToMainThread;
        _service = new GameClientService(OnPlayerEntityCreated);
    }

    /// <summary>状态日志（连接 / 重连 / 玩家通知 / 协议冒烟结果）。传了主线程桥时会排到主线程再触发。</summary>
    public event Action<string>? Status;

    /// <summary>本连接的玩家实体（CreatePlayerEntity 之后非空）</summary>
    public GamePlayer? Player => _player;

    public bool IsConnected => _session?.IsConnected == true;

    public bool Kicked => _session?.Kicked == true;

    /// <summary>
    /// 连接 gate。
    /// <paramref name="reconnect"/>=false：首连，发 <c>ClientRequestService(ServiceName, argv=UTF8 userId)</c>；
    /// <paramref name="reconnect"/>=true：带 <c>UserId</c> 连，发 <c>ClientRequestReconnect(userId, argv)</c>
    /// （验证服务端把已有玩家实体重新接回来；同一次连接内的断线自动重连走的是同一条路）。
    /// </summary>
    public async Task<bool> ConnectAsync(bool reconnect = false)
    {
        if (_session != null)
        {
            return true;
        }

        if (Interlocked.Exchange(ref _connectStarted, 1) == 1)
        {
            return false;
        }

        var config = new ClientConfig
        {
            Wss = _options.Wss,
            IgnoreCertificate = _options.IgnoreCertificate,
            // 首连用 ClientRequestService；ClientConfig.UserId 留空，
            // 这样自动重连时 Client.EnterServer 会用 GamePlayer.UserId（OnCreate 从 ClientInfo 解析出来的）
            ServiceName = reconnect ? string.Empty : _options.ServiceName,
            UserId = reconnect ? _options.UserId : string.Empty,
            Argv = _options.LoginArgv,
            AutoReconnect = _options.AutoReconnect,
            RequestTimeoutMs = _options.RequestTimeoutMs,
            ResyncTimeoutMs = 0,
            MinVersion = _options.MinVersion,
            MaxVersion = _options.MaxVersion,
            PostToMainThread = _postToMainThread,
        };

        var session = new client.Client(config, _service);
        session.OnConnected += connId => AddStatus($"connected connId={connId}");
        session.OnDisconnected += () => AddStatus("disconnected");
        session.OnReconnected += connId => AddStatus($"reconnected connId={connId}");
        _session = session;

        try
        {
            var ok = await session.Connect();
            AddStatus(ok ? "connect ok, waiting for player" : "connect FAILED");
            return ok;
        }
        catch (Exception e)
        {
            AddStatus("connect error: " + e.Message);
            return false;
        }
    }

    /// <summary>等玩家实体就绪（CreatePlayerEntity + OnCreate 解析完 ClientInfo 之后）</summary>
    public Task<GamePlayer> WaitPlayerAsync(TimeSpan timeout) => _playerCreated.Task.WaitAsync(timeout);

    /// <summary>
    /// 登录后拉一轮协议数据，验证整条链路：频道列表 / 任务列表 / 好友列表 / 背包信息 / 邮件列表。
    /// </summary>
    public async Task<IReadOnlyList<ProtocolCheck>> AfterLoginAsync(GamePlayer player)
    {
        var checks = new List<ProtocolCheck>
        {
            Check("聊天频道列表", await player.RequestChatChannels(),
                r => string.Join(",", r.Channels.Select(c => c.ChannelId))),
            Check("任务列表", await player.RequestQuestList(),
                r => $"active={r.Active.Count} available={r.Available.Count}"),
            Check("好友列表", await player.RequestFriendList(),
                r => $"friends={r.Friends.Count} used={r.Used}"),
            Check("背包信息", await player.RequestBagInfo(),
                r => $"capacity={r.Capacity} occupied={r.OccupiedSlots} version={r.Version}"),
            Check("邮件列表", await player.RequestMail(""),
                r => $"mails={r.Mails.Count}"),
        };

        foreach (var c in checks)
        {
            AddStatus($"{(c.Ok ? "ok" : "FAIL")} {c.Name}: {c.Detail}");
        }

        return checks;
    }

    /// <summary>
    /// 频道发言并等到服务器广播回来：先订阅 ChatMessage 事件 → 发 request → 等广播通知（超时算失败）。
    /// </summary>
    public async Task<ProtocolCheck> ChatRoundTripAsync(GamePlayer player, string channelId, string content,
        TimeSpan timeout)
    {
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnChat(ClientChatMessageNotify n) =>
            received.TrySetResult($"{n.Entry.SenderName}: {n.Entry.Content}");

        player.ChatMessage += OnChat;
        try
        {
            var sent = await player.SendChatMessage(channelId, content);
            if (!sent.IsOk)
            {
                return Emit(new ProtocolCheck("频道发言并收到广播", false, sent.Error));
            }

            var line = await received.Task.WaitAsync(timeout);
            return Emit(new ProtocolCheck("频道发言并收到广播", true, $"[{channelId}] {line}"));
        }
        catch (Exception e)
        {
            var detail = e is TimeoutException ? "等广播超时" : e.Message;
            return Emit(new ProtocolCheck("频道发言并收到广播", false, detail));
        }
        finally
        {
            player.ChatMessage -= OnChat;
        }
    }

    /// <summary>发一条频道消息（Stride 交互 / 自动发言用，不等广播）</summary>
    public async Task<bool> SendChatAsync(GamePlayer player, string content, string? channelId = null)
    {
        var result = await player.SendChatMessage(channelId ?? _options.ChatChannel, content);
        if (!result.IsOk)
        {
            AddStatus($"chat error: {result.Error}");
        }

        return result.IsOk;
    }

    /// <summary>给好友列表里的第一个人发私聊（Stride 演示键 T 用）</summary>
    public async Task SendPrivateAsync(GamePlayer player)
    {
        var friends = await player.RequestFriendList();
        if (!friends.IsOk || friends.Value.Friends.Count == 0)
        {
            AddStatus("私聊：没有好友");
            return;
        }

        var target = friends.Value.Friends[0].UserId;
        var result = await player.SendPrivateMessage(target, "hi from stride");
        AddStatus(result.IsOk ? $"已私聊 {target}" : $"私聊失败: {result.Error}");
    }

    /// <summary>关闭连接</summary>
    public async Task CloseAsync()
    {
        var session = _session;
        if (session == null)
        {
            return;
        }

        _session = null;
        await session.Close();
    }

    private void OnPlayerEntityCreated(GamePlayer player)
    {
        _player = player;
        player.Log += AddStatus;
        player.Created += p => _playerCreated.TrySetResult(p);
    }

    private ProtocolCheck Emit(ProtocolCheck check)
    {
        AddStatus($"{(check.Ok ? "ok" : "FAIL")} {check.Name}: {check.Detail}");
        return check;
    }

    private static ProtocolCheck Check<T>(string name, Result<T, string> result, Func<T, string> detail) =>
        result.IsOk
            ? new ProtocolCheck(name, true, detail(result.Value))
            : new ProtocolCheck(name, false, result.Error);

    private void AddStatus(string line)
    {
        var post = _postToMainThread;
        if (post == null)
        {
            Status?.Invoke(line);
            return;
        }

        post(() => Status?.Invoke(line));
    }
}
