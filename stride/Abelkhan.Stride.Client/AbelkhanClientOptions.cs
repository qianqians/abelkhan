namespace Abelkhan.Stride.Client;

/// <summary>
/// 全栈测试工程客户端的接入参数（Stride 启动器、无显示 Headless 客户端共用）。
///
/// 默认值对应 <c>abelkhan/tests/FullStackTest</c> 拉起的服务端：
///   gate 的 wss 口 9102，gate.EnterService = "logic"，登录 argv = UTF-8 的 userId。
/// </summary>
public sealed class AbelkhanClientOptions
{
    /// <summary>gate 的 WebSocket 地址</summary>
    public string Wss { get; set; } = "wss://127.0.0.1:9102/";

    /// <summary>首次进服要发 ClientRequestService 的服务名（gate 的 EnterService）</summary>
    public string ServiceName { get; set; } = "logic";

    /// <summary>多节点测试用：第二个 logic 节点的服务名（FullStackTest/config/hub2.json 的 ServiceName）</summary>
    public string SecondServiceName { get; set; } = "logic2";

    /// <summary>多节点测试用：第一个 logic 节点的 HubId（WhoAmI 断言用）</summary>
    public string PrimaryHubId { get; set; } = "logic-1";

    /// <summary>多节点测试用：第二个 logic 节点的 HubId（WhoAmI 断言 / 迁移目标）</summary>
    public string SecondHubId { get; set; } = "logic-2";

    /// <summary>
    /// 登录账号。全栈测试的约定：登录参数 argv = UTF-8 的 userId；
    /// 重连时也用它（ClientRequestReconnect.user_id 与 argv）。
    /// </summary>
    public string UserId { get; set; } = "u1";

    /// <summary>显式指定 argv；为空时按全栈测试约定用 UTF-8 的 UserId（见 <see cref="LoginArgv"/>）</summary>
    public byte[] Argv { get; set; } = [];

    /// <summary>跳过证书校验：gate 的 WebSocket 端口用自签证书</summary>
    public bool IgnoreCertificate { get; set; } = true;

    /// <summary>演示用：发言的频道 id</summary>
    public string ChatChannel { get; set; } = "world";

    /// <summary>演示用：每隔多久自动发一条频道消息（秒，0 = 不发）</summary>
    public double AutoChatIntervalSeconds { get; set; } = 8;

    /// <summary>断线后是否自动重连</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>request 等待回包超时（毫秒）</summary>
    public long RequestTimeoutMs { get; set; } = 10000;

    /// <summary>版本握手上报的最小版本</summary>
    public uint MinVersion { get; set; } = 0;

    /// <summary>版本握手上报的最大版本</summary>
    public uint MaxVersion { get; set; } = 0;

    /// <summary>登录参数：显式 Argv 优先；否则按测试服约定 = UTF-8 的 UserId</summary>
    public byte[] LoginArgv =>
        Argv.Length > 0 ? Argv : System.Text.Encoding.UTF8.GetBytes(UserId ?? string.Empty);
}
