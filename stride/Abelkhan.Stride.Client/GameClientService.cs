namespace Abelkhan.Stride.Client;

/// <summary>客户端实体工厂：把服务器下发的 entity_type 映射成 <see cref="GamePlayer"/>。</summary>
public sealed class GameClientService : client.Service
{
    private readonly Action<GamePlayer>? _onPlayerEntityCreated;

    public GameClientService(Action<GamePlayer>? onPlayerEntityCreated = null)
    {
        _onPlayerEntityCreated = onPlayerEntityCreated;
    }

    public override client.Player CreatePlayerEntity(string entityId, string entityType, byte[] argv)
    {
        var player = new GamePlayer(entityId, entityType);
        player.Attach();
        _onPlayerEntityCreated?.Invoke(player);
        return player;
    }
}
