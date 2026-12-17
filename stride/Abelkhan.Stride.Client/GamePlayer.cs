using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace Abelkhan.Stride.Client;

/// <summary>
/// 客户端玩家实体（对应服务端 <c>hub.Player</c>）。
///
/// 服务端 <c>CreatePlayerEntity.argv</c> 是 <c>ClientInfo()</c> 的 BSON（全栈测试 logic 返回
/// UserId / Nickname / Level）：<see cref="OnCreate"/> 里解析出来写到 <see cref="Entity.UserId"/>
/// （<c>client.Player.UserId</c>，断线自动重连时 Client 会拿它发 ClientRequestReconnect）等字段。
/// 同时把服务器推送的好友/聊天/帮会/任务通知转成人类可读日志。
/// </summary>
public sealed class GamePlayer(string entityId, string entityType) : client.Player(entityId, entityType)
{
    /// <summary>解析完服务器下发的实体数据（OnCreate）后触发</summary>
    public event Action<GamePlayer>? Created;

    /// <summary>实体被刷新（重连后重新下发 / RefreshEntity）后触发</summary>
    public event Action<GamePlayer>? Refreshed;

    /// <summary>任意一条人类可读的日志（示例里打到控制台 + 屏幕左上角）</summary>
    public event Action<string>? Log;

    /// <summary>最近 N 条聊天 / 通知，供 UI 消费</summary>
    public List<string> RecentMessages { get; } = new();

    public string Nickname { get; private set; } = string.Empty;

    public int Level { get; private set; }

    public override void OnCreate(byte[] argv)
    {
        ApplyServerInfo(argv);
        Add($"[登录] 玩家就绪 id={EntityId} user={UserId} nickname={Nickname} level={Level}");
        Created?.Invoke(this);
    }

    public override void OnRefresh(byte[] argv)
    {
        ApplyServerInfo(argv);
        Add($"[重连] 玩家实体已刷新 id={EntityId} user={UserId} nickname={Nickname} level={Level}");
        Refreshed?.Invoke(this);
    }

    /// <summary>解析服务端 ClientInfo（BSON）；字段缺省时保留原值</summary>
    private void ApplyServerInfo(byte[] argv)
    {
        if (argv is not { Length: > 0 })
        {
            return;
        }

        try
        {
            var doc = BsonSerializer.Deserialize<BsonDocument>(argv);
            if (doc.TryGetValue("UserId", out var userId) && userId.IsString && userId.AsString.Length > 0)
            {
                UserId = userId.AsString;
            }

            if (doc.TryGetValue("Nickname", out var nickname) && nickname.IsString)
            {
                Nickname = nickname.AsString;
            }

            if (doc.TryGetValue("Level", out var level) && level.IsNumeric)
            {
                Level = level.ToInt32();
            }
        }
        catch (Exception e)
        {
            Add($"[登录] 解析 ClientInfo 失败: {e.Message}");
        }
    }

    internal void Attach()
    {
        FriendRequested += n => Add($"[好友] 来自 {n.From.UserId} 的申请");
        FriendOnline += n => Add($"[好友] {n.UserId} 上线");
        FriendOffline += n => Add($"[好友] {n.UserId} 下线");
        FriendAdded += n => Add($"[好友] 已和 {n.UserId} 成为好友");
        FriendRemoved += n => Add($"[好友] {n.UserId} 把你删了");
        FriendAcceptTimeout += n => Add($"[好友] 同意 {n.UserId} 超时，可重试");

        ChatMessage += n => Add($"[{n.Entry.ChannelId}] {n.Entry.SenderName}: {n.Entry.Content}");
        ChatPrivate += n => Add($"[私聊] {n.Entry.SenderName}: {n.Entry.Content}");

        GuildUpdated += n => Add($"[帮会] 信息变了（{n.Reason}），请刷新");
        GuildInvited += n => Add($"[帮会] {n.InviterId} 邀请你加入 {n.GuildName}");
        GuildRemoved += n => Add($"[帮会] 已离开（{n.Reason}）");
        GuildTaskUpdated += n => Add($"[帮会] 任务 {n.Task.TaskId} → {n.Task.Status}");

        QuestUpdated += n => Add($"[任务] {n.Quest.QuestId} → {n.Quest.Status}");
    }

    private void Add(string line)
    {
        RecentMessages.Add(line);
        if (RecentMessages.Count > 32)
        {
            RecentMessages.RemoveAt(0);
        }

        Log?.Invoke(line);
    }
}
