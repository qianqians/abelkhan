using hub;
using Newtonsoft.Json;

namespace FullStackTest.Logic;

/// <summary>
/// 全栈测试工程的 logic 进程（hub 游戏逻辑宿主）。
///
/// 用法：Logic &lt;hub-config.json&gt;（与 <see cref="MainClass.RunMain"/> 一致，读 argv[0] 的 HubConfig JSON）。
///
/// 启动顺序：先 new MainClass() → 注册具体 Service → RunMain(args)。
/// hub 在 Run(cfg) 里会把全局邮件箱 / 商城 / 排行榜 / 好友 / 聊天 / 帮会 / 任务注入已注册的 Service。
/// </summary>
public static class Program
{
    private const string DefaultServiceName = "logic";

    public static void Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("用法: Logic <hub-config.json>");
            Environment.ExitCode = 1;
            return;
        }

        // 注册名必须与 gate 的 EnterService 一致：gate 把登录请求推到 entity_{EnterService}_server_mq，
        // hub 按已注册的服务名轮询这个队列。配置文件由 MainClass.RunMain 自己再读一遍。
        var cfg = JsonConvert.DeserializeObject<HubConfig>(File.ReadAllText(args[0]));
        var serviceName = string.IsNullOrWhiteSpace(cfg.ServiceName) ? DefaultServiceName : cfg.ServiceName;

        var hubId = string.IsNullOrWhiteSpace(cfg.HubId) ? "logic-1" : cfg.HubId;

        var main = new MainClass();
        var service = new GameService(main, hubId);
        main.RegisterService(serviceName, service);
        main.RunMain(args);
    }
}
