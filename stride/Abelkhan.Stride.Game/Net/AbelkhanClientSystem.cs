using Abelkhan.Stride.Client;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Games;
using Stride.Input;

namespace Abelkhan.Stride.Net;

/// <summary>
/// 网络系统：把 <see cref="AbelkhanGameClient"/>（引擎无关的客户端逻辑）跑在 Stride 的帧循环里。
///
/// 线程模型（接引擎最容易踩坑的地方）：
///   - 所有网络 IO / 报文解析在 SDK 内部的线程池上；
///   - 实体回调（OnCreate / 服务器 notify / request）与状态日志通过
///     <c>ClientConfig.PostToMainThread</c> 排到 <see cref="MainThreadDispatcher"/>；
///   - 每帧 <see cref="Update"/> 先 drain 这个队列，再处理输入；
///   - 主线程上装了 SynchronizationContext，所以 <c>await</c> 的续体也回到主线程。
/// </summary>
public sealed class AbelkhanClientSystem : GameSystem
{
    private readonly MainThreadDispatcher _dispatcher;
    private readonly AbelkhanClientOptions _options;
    private readonly AbelkhanGameClient _client;
    private readonly List<string> _status = new();

    private bool _connecting;
    private double _autoChatTimer;
    private bool _spacePrev;
    private bool _tPrev;

    // 注意 global::：命名空间是 Abelkhan.Stride.*，不加 global:: 时 Stride.Core 会被解析成 Abelkhan.Stride.Core
    public AbelkhanClientSystem(global::Stride.Core.IServiceRegistry services, MainThreadDispatcher dispatcher,
        AbelkhanClientOptions options) : base(services)
    {
        _dispatcher = dispatcher;
        _options = options;
        _client = new AbelkhanGameClient(options, dispatcher.Post);
        _client.Status += AddStatus;
    }

    public GamePlayer? Player => _client.Player;

    public override void Initialize()
    {
        base.Initialize();

        // 主线程装 SynchronizationContext：await 之后回到主线程
        SynchronizationContext.SetSynchronizationContext(_dispatcher);

        _ = ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        if (_connecting)
        {
            return;
        }

        _connecting = true;
        try
        {
            if (await _client.ConnectAsync())
            {
                _ = LoginAsync();
            }
        }
        catch (Exception e)
        {
            AddStatus("connect error: " + e.Message);
        }
        finally
        {
            _connecting = false;
        }
    }

    /// <summary>等玩家实体就绪后拉一轮协议数据（频道 / 任务 / 好友 / 背包 / 邮件）。</summary>
    private async Task LoginAsync()
    {
        try
        {
            var player = await _client.WaitPlayerAsync(TimeSpan.FromSeconds(10));
            AddStatus($"player ready id={player.EntityId} user={player.UserId} nickname={player.Nickname} level={player.Level}");
            await _client.AfterLoginAsync(player);
        }
        catch (Exception e)
        {
            AddStatus("after-login error: " + e.Message);
        }
    }

    public override void Update(GameTime gameTime)
    {
        // 1) 先把网络事件在本帧主线程上跑掉
        _dispatcher.Drain();

        var player = _client.Player;
        if (player == null)
        {
            if (!_connecting && !_client.IsConnected)
            {
                _ = ConnectAsync();
            }

            return;
        }

        var dt = gameTime.Elapsed.TotalSeconds;

        // 2) 自动发言（演示：证明发 -> 广播 -> 收到 的闭环）
        if (_options.AutoChatIntervalSeconds > 0)
        {
            _autoChatTimer += dt;
            if (_autoChatTimer >= _options.AutoChatIntervalSeconds)
            {
                _autoChatTimer = 0;
                _ = _client.SendChatAsync(player, $"hello from stride {DateTime.Now:HH:mm:ss}");
            }
        }

        // 3) 手动：空格发频道消息，T 给第一个好友发私聊
        if (Game.Input.HasKeyboard)
        {
            var space = Game.Input.IsKeyDown(Keys.Space);
            if (space && !_spacePrev)
            {
                _ = _client.SendChatAsync(player, "hello (space)");
            }

            _spacePrev = space;

            var t = Game.Input.IsKeyDown(Keys.T);
            if (t && !_tPrev)
            {
                _ = _client.SendPrivateAsync(player);
            }

            _tPrev = t;
        }

        // 4) 屏幕左上角显示状态 + 最近消息
        DrawOverlay();
    }

    private void DrawOverlay()
    {
        try
        {
            var player = _client.Player;
            var lines = new List<string> { $"abelkhan: {(_client.IsConnected ? "online" : "offline")}" };
            lines.AddRange(_status.TakeLast(4));
            lines.Add("空格=发言  T=私聊");
            lines.AddRange(player?.RecentMessages.TakeLast(8) ?? []);

            Game.DebugTextSystem.Print(string.Join(Environment.NewLine, lines), new Int2(8, 8),
                (Color4?)null, (TimeSpan?)null);
        }
        catch
        {
            // 覆盖层只是调试用，画不出来不影响游戏
        }
    }

    private void AddStatus(string line)
    {
        Console.WriteLine("[abelkhan] " + line);
        _status.Add(line);
        if (_status.Count > 16)
        {
            _status.RemoveAt(0);
        }
    }

    /// <summary>退出时关掉连接（由 Game 在 OnExiting 里调用）</summary>
    public void Shutdown()
    {
        _client.CloseAsync().GetAwaiter().GetResult();
    }
}
