using LanFileServer;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("LanFileServer.Server [--init | --local-only | --show-admin-token | --help]");
    Console.WriteLine("LANFILESERVER_CONFIG_DIR: 专用配置目录。无参数启动 HTTP/HTTPS 服务。");
    return 0;
}
if (args.Length > 0 && args is not ["--init"] and not ["--show-admin-token"] and not ["--local-only"])
{
    Console.Error.WriteLine("无法识别的参数。使用 --help 查看支持的命令。");
    return 2;
}
if (args is ["--show-admin-token"])
{
    if (Console.IsOutputRedirected || Console.IsInputRedirected || !File.Exists(AppPaths.ConfigPath))
    {
        Console.Error.WriteLine("仅允许在交互终端中查看已初始化实例的管理密钥。");
        return 1;
    }
    Console.WriteLine(PortableState.ReadAdminToken());
    return 0;
}

using var instance = PortableState.LockInstance();
var store = new ServerStore(AppContext.BaseDirectory);
if (args is ["--init"])
{
    Console.WriteLine($"配置已就绪：{store.ConfigPath}");
    return 0;
}

bool localOnly = args is ["--local-only"];
if (localOnly)
{
    NetworkHelpers.LocalOnly = true;
}
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
await using var app = builder.BuildLanFileServer(store, localOnly);
await app.RunAsync();
return 0;
