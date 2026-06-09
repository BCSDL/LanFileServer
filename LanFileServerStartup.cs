namespace LanFileServer;

/// <summary>
/// 配置 Windows 服务、依赖注入、CORS 和 Kestrel 监听端口。
/// </summary>
public static class LanFileServerStartup
{
    /// <summary>
    /// 注册 LanFileServer 后端运行所需的服务和主机设置。
    /// </summary>
    public static WebApplicationBuilder ConfigureLanFileServer(this WebApplicationBuilder builder, ServerStore store)
    {
        builder.Host.UseWindowsService();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<ServerEventHub>();
        builder.Services.AddHostedService<DiscoveryBroadcastService>();
        builder.Services.AddHostedService<SharedRootWatcherService>();
        builder.Services.AddCors(cors =>
        {
            cors.AddPolicy(LanFileServerEndpoints.CorsPolicyName, policy =>
                policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
        });

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (store.IsHttpEnabled)
            {
                kestrel.ListenAnyIP(store.Port);
            }

            if (store.IsHttpsEnabled)
            {
                var certificate = CertificateHelpers.LoadHttpsCertificate(store);
                if (certificate != null)
                {
                    kestrel.ListenAnyIP(store.HttpsPort, options => options.UseHttps(certificate));
                }
            }
        });

        return builder;
    }

    /// <summary>
    /// 输出启动信息，方便本地用户找到配置文件、管理页面和 HTTPS 指纹。
    /// </summary>
    public static WebApplication LogStartupInfo(this WebApplication app, ServerStore store)
    {
        Console.WriteLine($"[LanFileServer] 配置文件: {store.ConfigPath}");
        Console.WriteLine($"[LanFileServer] 管理密钥: {store.AdminToken}");
        Console.WriteLine($"[LanFileServer] 管理页面: http://{NetworkHelpers.GetLocalIPv4()}:{store.Port}/admin");
        if (store.IsHttpsEnabled)
        {
            var certificate = CertificateHelpers.GetHttpsCertificateInfo(store);
            Console.WriteLine($"[LanFileServer] App HTTPS: https://{NetworkHelpers.GetLocalIPv4()}:{store.HttpsPort}");
            Console.WriteLine($"[LanFileServer] HTTPS 证书指纹: {certificate.FingerprintSha256}");
        }

        return app;
    }
}
