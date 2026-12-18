# Abelkhan + Stride 客户端逻辑

把 `client`（ablekhan 的 C# 客户端 SDK）接进 Stride 4.4.1 的示例工程，同时是全栈测试工程
`abelkhan/tests/FullStackTest` 的客户端：**服务端 logic(hub) 的游戏逻辑在那边，客户端逻辑在这里**。
它同时是「引擎接入」的参考实现：**线程模型、连接生命周期、事件转发**都在这里示范一遍。

```
stride/
├── Abelkhan.Stride.Client/         # 引擎无关的客户端逻辑（net10.0 类库，不依赖 Stride）
│   ├── AbelkhanClientOptions.cs    # 接入参数（默认指向 FullStackTest：wss 9102 / service=logic / user=u1）
│   ├── AbelkhanClientCli.cs        # 命令行 / 环境变量解析（--wss/--service/--user/--channel/--autochat）
│   ├── GamePlayer.cs               # client.Player 子类：解析 ClientInfo BSON（UserId/Nickname/Level）+ 通知转事件
│   ├── GameClientService.cs        # client.Service：CreatePlayerEntity → GamePlayer
│   └── AbelkhanGameClient.cs       # 会话封装：连接/登录/重连 + 登录后协议冒烟（频道/任务/好友/背包/邮件）
├── Abelkhan.Stride.Game/           # 游戏本体（net10.0，Game Studio 用 .sdpkg 打开）
│   ├── AbelkhanGame.cs             # Game 子类：装主线程调度器 + 注册网络系统
│   ├── FreeCameraController.cs     # 模板自带风格的自由相机（和网络无关）
│   ├── Net/
│   │   ├── MainThreadDispatcher.cs # 主线程队列 + SynchronizationContext
│   │   └── AbelkhanClientSystem.cs # GameSystem：连接 / 每帧 drain / 输入 / 覆盖层
│   ├── Assets/                     # Stride 场景 / 渲染配置（来自官方模板）
│   └── Abelkhan.Stride.Game.sdpkg  # Game Studio 的工程包清单
├── Abelkhan.Stride.Windows/        # Windows 启动器（net10.0-windows）
├── Abelkhan.Stride.Headless/       # 无显示环境（CI/沙箱）跑同一套客户端逻辑的控制台客户端
└── Abelkhan.Stride.slnx
```

## 1. 版本对齐

Stride **4.4.1 的目标框架就是 `net10.0`**，和 `client` / `engine` / `consts` / `proto` 完全一致，
所以**不需要**多目标（`docs/client-engine-integration.md` 里那条建议是针对 4.2/4.3 的）。

```
stride.engine/4.4.1/lib/net10.0/Stride.Engine.dll
```

## 2. 登录约定（对齐 FullStackTest 服务端）

- gate `EnterService = "logic"`，gate 的 wss 端口 `9102`（自签证书，`IgnoreCertificate = true`）。
- 首连：`ClientConfig.ServiceName = "logic"`、`Argv = UTF-8(userId)`、`ClientConfig.UserId` 留空
  → 客户端发 `ClientRequestService("logic", argv)`。
- 服务端 `CreatePlayerEntity.argv` 是 `ClientInfo` 的 BSON（UserId / Nickname / Level）；
  `GamePlayer.OnCreate` 解析后把 `UserId` 写到 `client.Player.UserId`，断线自动重连时
  `Client.EnterServer` 自动用 `Player.UserId` 发 `ClientRequestReconnect(userId, argv)`。
- `AbelkhanGameClient.ConnectAsync(reconnect: true)` 则直接带 `ClientConfig.UserId` 连，
  发 `ClientRequestReconnect`（验证重连接回已有玩家实体）。

## 3. 线程模型（接引擎最容易踩的坑）

| 阶段 | 跑在哪个线程 |
|---|---|
| WebSocket 收包、protobuf 解析、`Client` 内部状态机 | SDK 线程池 |
| `Entity.OnCreate` / `OnRefresh` / 服务器 notify / request handler | **主线程**（通过 `ClientConfig.PostToMainThread`） |
| 状态日志回调（`AbelkhanGameClient.Status`） | **主线程**（传了 `postToMainThread` 时） |
| 游戏逻辑 / `await player.Xxx()` 之后的续体 | **主线程**（主线程装了 `SynchronizationContext`） |

三个关键点：

1. **`ClientConfig.PostToMainThread = dispatcher.Post`** —— SDK 把实体回调排进主线程队列，
   并等它执行完才放行队列里的下一个（保序、不并发访问游戏对象）。
2. **主线程上 `SynchronizationContext.SetSynchronizationContext(dispatcher)`** ——
   这样 `await` 的续体也回到主线程，handler 里可以直接改 `Entity.Transform`。
3. **每帧 `dispatcher.Drain()`** —— 在 `AbelkhanClientSystem.Update` 的第一行，
   见 `Net/AbelkhanClientSystem.cs`。

> 队列只在该帧 drain：如果一帧内产生超过 `Drain(max)` 条回调，剩下的下一帧继续处理。

## 4. 跑起来

```bash
# 1) 起全栈测试服务端（consul + redis + gate + logic，见 abelkhan/tests/FullStackTest/README.md）
powershell -ExecutionPolicy Bypass -File abelkhan\tests\FullStackTest\scripts\start-server.ps1

# 2) 构建
dotnet build stride/Abelkhan.Stride.slnx

# 3a) 无显示环境（CI / 沙箱）：同一套客户端逻辑，失败退出码非 0
#     --scenario=smoke（默认）| takeover-same | takeover-cross | migrate | all
dotnet run --project stride/Abelkhan.Stride.Headless -- --user=u1 --channel=world
dotnet run --project stride/Abelkhan.Stride.Headless -- --scenario=all      # 顶号/迁移全场景（需要双 logic 节点）

# 3b) Windows（Stride）
stride/Bin/Windows/Debug/Abelkhan.Stride.Windows.exe \
    --wss=wss://127.0.0.1:9102/ --service=logic --user=u1 --channel=world --autochat=8
```

也支持环境变量：`ABLEKHAN_WSS` / `ABLEKHAN_SERVICE` / `ABLEKHAN_SERVICE2` / `ABLEKHAN_HUB1` / `ABLEKHAN_HUB2` /
`ABLEKHAN_USER` / `ABLEKHAN_CHANNEL` / `ABLEKHAN_AUTOCHAT` / `ABLEKHAN_SCENARIO`。
不带参数时默认就是 `wss://127.0.0.1:9102/` / `logic` / `logic2` / `logic-1` / `logic-2` / `u1` / `world`。

Headless 场景（`--scenario=`）：

| 场景 | 内容 |
|---|---|
| `smoke`（默认） | 登录（`ClientRequestService`）→ 频道/任务/好友/背包/邮件五项协议 → 发言广播 → `ClientRequestReconnect` 重连 → 再来一遍 |
| `takeover-same` | 同一账号两次登录都走 `logic`（hub-1）：旧客户端收到 `KickOff`，新客户端复用同一实体、`level` 保留 |
| `takeover-cross` | 先在 `logic`（hub-1）登录并 `set_level 7`，再用 `logic2`（hub-2）登录：旧客户端被跨 hub 顶号踢下线，新 hub 从 Redis 存档读到 `level=7` |
| `migrate` | 在 hub-1 登录并 `set_level 42` → `fullstack_test_migrate` 迁到 `logic-2` → 等 gate re-point 的实体刷新（`GamePlayer.Refreshed`）→ `who_am_i` 显示 `logic-2`、`entityId` 不变、`level=42`、连接未被踢 → 发言广播正常 |
| `all` | 依次跑上面四个场景（后三个用 `<user>-same/-cross/-mig` 独立账号避免存档/冷却互相干扰） |

多节点测试协议（`proto/fullstack_test.proto`）由 `AbelkhanGameClient` 封装成 `WhoAmIAsync` / `SetLevelAsync` / `MigrateAsync`。

Stride 进来之后：

- 屏幕左上角叠加显示连接状态、协议冒烟结果、最近 8 条聊天；
- **空格** 发一条频道消息，**T** 给第一个好友发私聊；
- `--autochat=<秒>` 每隔 N 秒自动发一条（证明「发 → 广播 → 收到」闭环）。

用 **Game Studio** 打开 `Abelkhan.Stride.Game/Abelkhan.Stride.Game.sdpkg` 即可编辑场景。

## 5. 生命周期

```
Game.Initialize (主线程)
  ├─ SynchronizationContext = MainThreadDispatcher
  ├─ GameSystems.Add(new AbelkhanClientSystem(..., new AbelkhanGameClient(options, dispatcher.Post)))
  └─ AbelkhanGameClient.ConnectAsync()               → gate accept
       └─ 收到 NotifyConnID → 客户端发 VersionHandshake / ClientRequestService("logic", UTF8(userId))
            └─ hub 建实体 → CreatePlayerEntity → Client.UpsertEntity → Post 到主线程
                 └─ GameClientService.CreatePlayerEntity → GamePlayer
                      └─ OnCreate 解析 ClientInfo BSON（UserId/Nickname/Level）→ Created → AfterLoginAsync
```

退出时 `Game.OnExiting` → `AbelkhanClientSystem.Shutdown()` → `client.Close()`。

## 6. 已验证 / 未验证

- ✅ `dotnet build stride/Abelkhan.Stride.slnx` —— 0 错误。
- ✅ `Abelkhan.Stride.Headless` 对 FullStackTest 服务端（双 logic 节点）跑通 `--scenario=all`：
  smoke / 同 hub 顶号 / 跨 hub 顶号 / 跨 hub 迁移 全部断言通过 → `[headless] PASS`；
  `abelkhan/tests/FullStackTest/scripts/run-e2e.ps1` 一键起服→测试→停服 → `[e2e] PASS`。
- ✅ 主线程桥本身的语义有自动化测试保障：`abelkhan/tests/ProtocolSmoke` 的
  「引擎接入：ClientConfig.PostToMainThread 主线程桥」一节，断言 notify 全部跑在同一个线程且保序。
- ⚠️ 在无显示 / 无输入设备的沙箱里，Stride 会在 `DirectInput` 初始化时抛 `SharpDXException`
  （`HRESULT: 0x80004005`），这是运行环境限制，不是接入代码的问题（所以同套逻辑提供了 Headless 入口）。

## 7. 换成你自己的游戏

1. 把 `GamePlayer` 换成你的玩家实体（继承 `client.Player`），在 `OnCreate` 里解析服务器下发的 `argv`。
2. 事件订阅按需保留（`FriendRequested` / `ChatMessage` / `GuildInvited` / `QuestUpdated` …）。
3. 协议封装直接用（`player.SendChatMessage`、`player.CreateGuild`、`player.AcceptQuest`…），见
   `client/Player.*.cs` 与 `docs/*.md` 的「客户端（C# SDK）」小节。
