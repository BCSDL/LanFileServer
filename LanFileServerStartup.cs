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
        builder.Services.AddDeploymentSecurity(store);
        builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
            options.MultipartBodyLengthLimit = store.NetworkSecuritySnapshot().MaxUploadBytes);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            NetworkSecurityConfig security = store.NetworkSecuritySnapshot();
            kestrel.Limits.MaxRequestBodySize = security.MaxUploadBytes;
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            kestrel.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);

            if (security.DeploymentMode != DeploymentModes.Lan)
            {
                // 公网模式始终保留仅回环可达的管理/代理后端，绝不为该端口创建公网规则。
                kestrel.ListenLocalhost(store.Port);
            }
            else if (store.IsHttpEnabled)
            {
                kestrel.ListenAnyIP(store.Port);
            }

            if (store.IsHttpsEnabled && security.DeploymentMode != DeploymentModes.ReverseProxy)
            {
                var certificate = CertificateHelpers.LoadHttpsCertificate(store);
                if (certificate != null)
                {
                    store.ListenerCertificate = CertificateHelpers.FromCertificate(certificate);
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
        Console.WriteLine("[LanFileServer] 管理页面仅按配置的管理网络边界开放");
        Console.WriteLine($"[LanFileServer] 本机管理页面: http://127.0.0.1:{store.Port}/admin");
        if (store.IsHttpsEnabled &&
            store.Snapshot().NetworkSecurity.DeploymentMode != DeploymentModes.ReverseProxy)
        {
            var certificate = CertificateHelpers.GetHttpsCertificateInfo(store);
            Console.WriteLine($"[LanFileServer] App HTTPS: https://{NetworkHelpers.GetLocalIPv4()}:{store.HttpsPort}");
            Console.WriteLine($"[LanFileServer] HTTPS 证书指纹: {certificate.FingerprintSha256}");
        }

        return app;
    }
}
