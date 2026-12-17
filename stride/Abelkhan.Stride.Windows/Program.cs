using Abelkhan.Stride;
using Abelkhan.Stride.Client;

// Stride 的 Windows 启动器：只负责拼接入参数，然后跑 Game。
//
//   Abelkhan.Stride.Windows.exe --wss=wss://127.0.0.1:9102/ --service=logic --user=u1
//
// 也可以用环境变量：ABLEKHAN_WSS / ABELKHAN_SERVICE / ABELKHAN_USER / ABELKHAN_CHANNEL / ABELKHAN_AUTOCHAT
// 默认值指向 abelkhan/tests/FullStackTest 拉起的服务端（gate wss 9102 / EnterService=logic / uid=u1）。

var options = AbelkhanClientCli.FromArgsAndEnv(Environment.GetCommandLineArgs().Skip(1).ToArray());

Console.WriteLine($"[abelkhan] wss={options.Wss} service='{options.ServiceName}' user='{options.UserId}' channel='{options.ChatChannel}'");

using var game = new AbelkhanGame(options);
game.Run();
