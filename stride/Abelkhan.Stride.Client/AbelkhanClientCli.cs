namespace Abelkhan.Stride.Client;

/// <summary>
/// 命令行 / 环境变量解析（Stride Windows 启动器与 Headless 客户端共用）：
///   --wss=wss://127.0.0.1:9102/ --service=logic --user=u1 --channel=world --autochat=8
/// 多节点测试：--service2=logic2 --hub1=logic-1 --hub2=logic-2（或 ABELKHAN_SERVICE2 / ABELKHAN_HUB1 / ABELKHAN_HUB2）
/// 或环境变量 ABELKHAN_WSS / ABELKHAN_SERVICE / ABELKHAN_USER / ABELKHAN_CHANNEL / ABELKHAN_AUTOCHAT。
/// 环境变量优先于命令行；都没给时用 <see cref="AbelkhanClientOptions"/> 的默认值（指向 FullStackTest 服务端）。
/// </summary>
public static class AbelkhanClientCli
{
    public static AbelkhanClientOptions FromArgsAndEnv(string[] args, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        string? Env(string name)
        {
            var value = getEnv(name);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        // args 是 Main 的参数（不含程序名）；Program 里传 Environment.GetCommandLineArgs() 时要跳过 [0]
        string? Arg(string name)
        {
            var prefix = "--" + name + "=";
            return args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
        }

        var defaults = new AbelkhanClientOptions();
        var options = new AbelkhanClientOptions
        {
            Wss = Env("ABLEKHAN_WSS") ?? Arg("wss") ?? defaults.Wss,
            ServiceName = Env("ABLEKHAN_SERVICE") ?? Arg("service") ?? defaults.ServiceName,
            SecondServiceName = Env("ABLEKHAN_SERVICE2") ?? Arg("service2") ?? defaults.SecondServiceName,
            PrimaryHubId = Env("ABLEKHAN_HUB1") ?? Arg("hub1") ?? defaults.PrimaryHubId,
            SecondHubId = Env("ABLEKHAN_HUB2") ?? Arg("hub2") ?? defaults.SecondHubId,
            UserId = Env("ABLEKHAN_USER") ?? Arg("user") ?? defaults.UserId,
            ChatChannel = Env("ABLEKHAN_CHANNEL") ?? Arg("channel") ?? defaults.ChatChannel,
            AutoChatIntervalSeconds = defaults.AutoChatIntervalSeconds,
        };

        if (double.TryParse(Env("ABLEKHAN_AUTOCHAT") ?? Arg("autochat"), out var interval))
        {
            options.AutoChatIntervalSeconds = interval;
        }

        return options;
    }
}
