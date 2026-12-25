namespace LanFileServer;

/// <summary>
/// 为桌面服务与无桌面服务配置相同的依赖、网络策略和 HTTP 接口。
/// </summary>
public static class LanFileServerStartup
{
    /// <summary>装配两种宿主共用的请求管道，确保认证、路由与代理策略一致。</summary>
    public static WebApplication BuildLanFileServer(this WebApplicationBuilder builder, ServerStore store, bool localOnly = false)
    {
        // 先确认日志库可读，避免升级后首次文件操作才发现数据库不可用。
        _ = store.Audit.Search(pageSize: 5);
        builder.ConfigureLanFileServer(store, localOnly);
        var app = builder.Build();
        if (store.NetworkSecuritySnapshot().DeploymentMode == DeploymentModes.ReverseProxy)
        {
            app.UseForwardedHeaders();
        }
        app.UseRouting();
        app.UseDeploymentSecurity(store);
        app.UseCors(LanFileServerEndpoints.CorsPolicyName);
        app.LogStartupInfo(store, localOnly);
        app.MapLanFileServerEndpoints();
        return app;
    }

    /// <summary>
    /// 注册 LanFileServer 后端运行所需的服务和主机设置。
    /// </summary>
    public static WebApplicationBuilder ConfigureLanFileServer(this WebApplicationBuilder builder, ServerStore store, bool localOnly = false)
    {
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<ServerEventHub>();
        builder.Services.AddHostedService<AuditWriter>();
        if (!localOnly)
        {
            builder.Services.AddHostedService<DiscoveryBroadcastService>();
        }
        builder.Services.AddHostedService<SharedRootWatcherService>();
        builder.Services.AddHostedService<VersionWorker>();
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
                if (localOnly)
                {
                    kestrel.Listen(System.Net.IPAddress.Loopback, store.Port);
                }
                else
                {
                    kestrel.ListenAnyIP(store.Port);
                }
            }

            if (store.IsHttpsEnabled && security.DeploymentMode != DeploymentModes.ReverseProxy)
            {
                var certificate = CertificateHelpers.LoadHttpsCertificate(store);
                if (certificate != null)
                {
                    store.ListenerCertificate = CertificateHelpers.FromCertificate(certificate);
                    if (localOnly)
                    {
                        kestrel.Listen(System.Net.IPAddress.Loopback, store.HttpsPort, options => options.UseHttps(certificate));
                    }
                    else
                    {
                        kestrel.ListenAnyIP(store.HttpsPort, options => options.UseHttps(certificate));
                    }
                }
            }
        });

        return builder;
    }

    /// <summary>
    /// 输出启动信息，方便本地用户找到配置文件、管理页面和 HTTPS 指纹。
    /// </summary>
    public static WebApplication LogStartupInfo(this WebApplication app, ServerStore store, bool localOnly = false)
    {
        Console.WriteLine($"[LanFileServer] 配置文件: {store.ConfigPath}");
        Console.WriteLine("[LanFileServer] 管理页面仅按配置的管理网络边界开放");
        string adminUrl = store.IsHttpEnabled || store.NetworkSecuritySnapshot().DeploymentMode != DeploymentModes.Lan
            ? $"http://127.0.0.1:{store.Port}/admin"
            : $"https://localhost:{store.HttpsPort}/admin";
        Console.WriteLine($"[LanFileServer] 本机管理页面: {adminUrl}");
        if (store.IsHttpsEnabled &&
            store.Snapshot().NetworkSecurity.DeploymentMode != DeploymentModes.ReverseProxy)
        {
            var certificate = store.ListenerCertificate ?? CertificateHelpers.GetHttpsCertificateInfo(store);
            string host = localOnly ? "127.0.0.1" : NetworkHelpers.GetLocalIPv4();
            Console.WriteLine($"[LanFileServer] App HTTPS: https://{host}:{store.HttpsPort}");
            Console.WriteLine($"[LanFileServer] HTTPS 证书指纹: {certificate.FingerprintSha256}");
        }

        return app;
    }
}
