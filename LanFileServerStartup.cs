namespace LanFileServer;

/// <summary>
/// Configures host services, Windows service integration, CORS, and Kestrel for the LAN file server.
/// </summary>
public static class LanFileServerStartup
{
    /// <summary>
    /// Adds all services and host settings required by the LanFileServer backend.
    /// </summary>
    public static WebApplicationBuilder ConfigureLanFileServer(this WebApplicationBuilder builder, ServerStore store)
    {
        builder.Host.UseWindowsService();
        builder.Services.AddSingleton(store);
        builder.Services.AddHostedService<DiscoveryBroadcastService>();
        builder.Services.AddCors(cors =>
        {
            cors.AddPolicy(LanFileServerEndpoints.CorsPolicyName, policy =>
                policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
        });

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenAnyIP(store.Port);
        });

        return builder;
    }

    /// <summary>
    /// Writes startup details that help local users find the configuration file and admin page.
    /// </summary>
    public static WebApplication LogStartupInfo(this WebApplication app, ServerStore store)
    {
        Console.WriteLine($"[LanFileServer] 配置文件: {store.ConfigPath}");
        Console.WriteLine($"[LanFileServer] 管理密钥: {store.AdminToken}");
        Console.WriteLine($"[LanFileServer] 管理页面: http://{NetworkHelpers.GetLocalIPv4()}:{store.Port}/admin");
        return app;
    }
}
