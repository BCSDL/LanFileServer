using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;

namespace LanFileServer;

/// <summary>集中配置公网边界、可信代理、限流和管理员控制面保护。</summary>
public static class DeploymentSecurity
{
    /// <summary>配对阶段使用的严格限流策略。</summary>
    public const string PairingRatePolicy = "pairing";

    /// <summary>审批轮询与断线重连独立计数，不占用提交配对码的额度。</summary>
    public const string PairStatusRatePolicy = "pair-status";

    /// <summary>管理员接口使用的限流策略。</summary>
    public const string AdminRatePolicy = "admin";

    /// <summary>上传、下载和预览使用的并发限制策略。</summary>
    public const string TransferRatePolicy = "transfer";

    /// <summary>注册零信任边界所需的 CORS、转发头和请求限流服务。</summary>
    public static IServiceCollection AddDeploymentSecurity(this IServiceCollection services, ServerStore store)
    {
        NetworkSecurityConfig security = store.NetworkSecuritySnapshot();
        EnterpriseIdentity.Parse(Environment.GetEnvironmentVariable("LFS_OIDC_ISSUER"),
            Environment.GetEnvironmentVariable("LFS_OIDC_AUDIENCE"))?.Configure(services);
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (string address in security.TrustedProxyAddresses)
            {
                if (IPAddress.TryParse(address, out IPAddress? parsed))
                {
                    options.KnownProxies.Add(parsed);
                }
            }
        });

        services.AddCors(cors => cors.AddPolicy(LanFileServerEndpoints.CorsPolicyName, policy =>
        {
            policy.SetIsOriginAllowed(origin => IsAllowedOrigin(store, origin))
                .AllowAnyHeader()
                .AllowAnyMethod();
        }));

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (rejection, _) =>
            {
                bool timed = rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out var delay);
                var response = rejection.HttpContext.Response;
                response.Headers.RetryAfter = timed
                    ? Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : "1";
                response.Headers["X-LFS-Limit"] = timed ? "frequency" : "concurrency";
                return ValueTask.CompletedTask;
            };
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (!store.IsRateLimitingEnabled)
                {
                    return RateLimitPartition.GetNoLimiter("disabled");
                }

                // 播放器会把同一文件拆成大量 Range 请求；按配对限速，不挤占列表等操作的额度。
                if (IsPlaybackRange(context.Request, store))
                {
                    return RateLimitPartition.GetTokenBucketLimiter(
                        "media:" + ClientPartition(context),
                        _ => new TokenBucketRateLimiterOptions
                        {
                            TokenLimit = 192,
                            TokensPerPeriod = 96,
                            ReplenishmentPeriod = TimeSpan.FromMilliseconds(500),
                            QueueLimit = 0,
                            AutoReplenishment = true
                        });
                }

                return RateLimitPartition.GetFixedWindowLimiter(
                    ClientPartition(context),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 600,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });
            options.AddPolicy(PairingRatePolicy, context => FixedWindowPartition(store, context, 12, TimeSpan.FromMinutes(1)));
            options.AddPolicy(PairStatusRatePolicy, context => FixedWindowPartition(store, context, 60, TimeSpan.FromMinutes(1)));
            options.AddPolicy(AdminRatePolicy, context => FixedWindowPartition(store, context, 240, TimeSpan.FromMinutes(1)));
            options.AddPolicy(TransferRatePolicy, context =>
            {
                if (!store.IsRateLimitingEnabled)
                {
                    return RateLimitPartition.GetNoLimiter("disabled");
                }

                return RateLimitPartition.GetConcurrencyLimiter(
                    ClientPartition(context),
                    _ => new ConcurrencyLimiterOptions
                    {
                        PermitLimit = 8,
                        QueueLimit = 2,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                    });
            });
        });

        return services;
    }

    /// <summary>按当前部署模式启用可信转发头、安全响应头、Host 与管理面校验。</summary>
    public static WebApplication UseDeploymentSecurity(this WebApplication app, ServerStore store)
    {
        app.Use(async (context, next) =>
        {
            NetworkSecurityConfig security = store.NetworkSecuritySnapshot();
            if (!store.GuestPickup.Allows(context.Connection.LocalIpAddress, context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            ApplySecurityHeaders(
                context.Response,
                context.Request.IsHttps && security.DeploymentMode != DeploymentModes.Lan);
            if (context.Request.Path.StartsWithSegments("/share"))
            {
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            }
            if (!IsAllowedHost(context, security))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Host 不在服务器允许列表中");
                return;
            }

            bool publicHost = IsConfiguredPublicHost(context.Request.Host.Host, security);
            // 不对携带凭据的请求做协议重定向。本机桌面管理页仍可使用回环 HTTP。
            if (!context.Request.IsHttps && (context.Request.Path.StartsWithSegments("/api/pair") ||
                (context.Request.Path.StartsWithSegments("/api") && context.Request.Headers.ContainsKey("Authorization") &&
                 !(IsLoopback(context.Connection.RemoteIpAddress) && !publicHost && store.HasAdminToken(context.Request)))))
            {
                context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                await context.Response.WriteAsync("配对和已授权客户端必须使用 HTTPS");
                return;
            }
            if (IsAdminPath(context.Request.Path) &&
                ((security.DeploymentMode == DeploymentModes.ReverseProxy && publicHost) ||
                 !IsAdminRequestAllowed(context, security)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("管理页面只允许从本机或管理员配置的受信任网络访问");
                return;
            }

            bool remotePublicRequest = security.DeploymentMode != DeploymentModes.Lan &&
                (publicHost || !IsLoopback(context.Connection.RemoteIpAddress));
            if (remotePublicRequest && security.RequireHttpsForRemote && !context.Request.IsHttps)
            {
                if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                {
                    string target = BuildHttpsRedirect(security, context.Request);
                    context.Response.Redirect(target, permanent: true, preserveMethod: true);
                }
                else
                {
                    context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                    await context.Response.WriteAsync("公网请求必须使用 HTTPS");
                }
                return;
            }

            await next();
        });

        app.UseRateLimiter();
        if (app.Services.GetService<EnterpriseIdentity>() is { } enterprise)
        {
            app.Use(async (context, next) =>
            {
                if (!await enterprise.AllowsAsync(context, store))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next();
            });
        }
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (!(path.StartsWithSegments("/api/download") || path.StartsWithSegments("/api/download-zip") ||
                  path.StartsWithSegments("/api/view") || path.StartsWithSegments("/api/stream") ||
                  path.StartsWithSegments("/api/preview") || path.StartsWithSegments("/api/thumbnail") ||
                  path.StartsWithSegments("/api/media")))
            {
                await next();
                return;
            }
            context.Response.Headers.CacheControl = "private, no-store";
            string? root = path.StartsWithSegments("/api/download-zip") || path.StartsWithSegments("/api/media")
                ? null : context.Request.Query["rootId"].FirstOrDefault();
            var id = store.RegisterRead(context, root);
            try
            {
                await next();
            }
            finally
            {
                store.FinishRead(id);
            }
        });
        return app;
    }

    /// <summary>判断远端地址是否能访问管理员控制面。</summary>
    public static bool IsAdminRequestAllowed(HttpContext context, NetworkSecurityConfig security)
    {
        IPAddress? address = context.Connection.RemoteIpAddress;
        if (IsLoopback(address))
        {
            return true;
        }

        return security.AdminAccessMode == AdminAccessModes.TrustedNetworks &&
            security.TrustedAdminNetworks.Any(cidr => IpNetwork.Contains(cidr, address));
    }

    private static RateLimitPartition<string> FixedWindowPartition(
        ServerStore store,
        HttpContext context,
        int permitLimit,
        TimeSpan window)
    {
        if (!store.IsRateLimitingEnabled)
        {
            return RateLimitPartition.GetNoLimiter("disabled");
        }

        return RateLimitPartition.GetFixedWindowLimiter(
            ClientPartition(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    }

    private static bool IsPlaybackRange(HttpRequest request, ServerStore store)
    {
        if (!request.IsHttps || !HttpMethods.IsGet(request.Method) || request.Path != "/api/stream" ||
            !request.Headers.ContainsKey("Range") ||
            !System.Net.Http.Headers.RangeHeaderValue.TryParse(request.Headers.Range.ToString(), out var range) ||
            !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1)
        {
            return false;
        }
        var auth = store.Authenticate(request);
        if (auth.Client == null)
        {
            return false;
        }
        string? rootId = request.Query["rootId"].FirstOrDefault();
        var root = string.IsNullOrWhiteSpace(rootId) ? store.FirstRoot() : store.FindRoot(rootId.Trim());
        return root != null && AccessPolicy.Effective(auth, root).Preview;
    }

    private static string ClientPartition(HttpContext context)
    {
        string token = SecurityHelpers.ExtractBearerToken(context.Request);
        if (!string.IsNullOrWhiteSpace(token))
        {
            return "token:" + SecurityHelpers.Sha256(token)[..16];
        }
        return "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
    }

    private static bool IsAllowedOrigin(ServerStore store, string origin)
    {
        NetworkSecurityConfig security = store.NetworkSecuritySnapshot();
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return security.DeploymentMode == DeploymentModes.Lan &&
                Uri.TryCreate(origin, UriKind.Absolute, out uri) &&
                IsPrivateOrLoopbackHost(uri.Host);
        }

        return security.AllowedCorsOrigins.Contains(uri.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase) ||
            PublicHosts(security).Contains(uri.Host, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsAllowedHost(HttpContext context, NetworkSecurityConfig security)
    {
        if (security.DeploymentMode == DeploymentModes.Lan || IsLoopback(context.Connection.RemoteIpAddress))
        {
            return true;
        }

        if (IsAdminPath(context.Request.Path) && IsAdminRequestAllowed(context, security))
        {
            return true;
        }

        string host = context.Request.Host.Host.TrimEnd('.');
        return PublicHosts(security).Contains(host, StringComparer.OrdinalIgnoreCase) ||
            security.AllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> PublicHosts(NetworkSecurityConfig security)
    {
        foreach (string? value in new[] { security.PublicHttpsBaseUrl, security.PublicHttpBaseUrl })
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
            {
                yield return uri.Host.TrimEnd('.');
            }
        }
        foreach (NetworkEndpointMapping endpoint in security.Endpoints)
        {
            if (Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out Uri? uri))
            {
                yield return uri.Host.TrimEnd('.');
            }
        }
    }

    private static bool IsConfiguredPublicHost(string host, NetworkSecurityConfig security)
    {
        string normalized = host.TrimEnd('.');
        return PublicHosts(security).Contains(normalized, StringComparer.OrdinalIgnoreCase) ||
            security.AllowedHosts.Contains(normalized, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsAdminPath(PathString path)
    {
        return path.StartsWithSegments("/admin") || path.StartsWithSegments("/api/admin");
    }

    private static bool IsLoopback(IPAddress? address)
    {
        return address != null && (IPAddress.IsLoopback(address) ||
            (address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4())));
    }

    private static bool IsPrivateOrLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return IPAddress.TryParse(host, out IPAddress? address) &&
            (IsLoopback(address) || IpNetwork.IsPrivate(address));
    }

    private static string BuildHttpsRedirect(NetworkSecurityConfig security, HttpRequest request)
    {
        string baseUrl = security.PublicHttpsBaseUrl?.TrimEnd('/') ?? "https://" + request.Host.Host;
        return baseUrl + request.PathBase + request.Path + request.QueryString;
    }

    private static void ApplySecurityHeaders(HttpResponse response, bool isHttps)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        response.Headers["Content-Security-Policy"] =
            "default-src 'self'; base-uri 'none'; frame-ancestors 'none'; object-src 'none'; " +
            "img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; frame-src 'self' blob:";
        response.Headers["Cache-Control"] = "no-store";
        if (isHttps)
        {
            response.Headers["Strict-Transport-Security"] = "max-age=31536000";
        }
    }
}

/// <summary>最小化 CIDR 校验工具，仅用于管理员私有网络白名单。</summary>
internal static class IpNetwork
{
    public static bool IsPrivateNetwork(string cidr)
    {
        string[] parts = cidr.Split('/', 2, StringSplitOptions.TrimEntries);
        if (!IPAddress.TryParse(parts[0], out IPAddress? network))
        {
            return false;
        }
        int bits = network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
        if (parts.Length != 2 || !int.TryParse(parts[1], out int prefix) || prefix < 0 || prefix > bits)
        {
            return false;
        }
        return IsPrivate(network);
    }

    public static bool Contains(string cidr, IPAddress? address)
    {
        if (address == null)
        {
            return false;
        }
        string[] parts = cidr.Split('/', 2, StringSplitOptions.TrimEntries);
        if (!IPAddress.TryParse(parts[0], out IPAddress? network))
        {
            return false;
        }
        int bits = network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
        int prefix = parts.Length == 1 ? bits : int.TryParse(parts[1], out int parsed) ? parsed : -1;
        if (prefix < 0 || prefix > bits)
        {
            return false;
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (network.AddressFamily != address.AddressFamily)
        {
            return false;
        }

        byte[] networkBytes = network.GetAddressBytes();
        byte[] addressBytes = address.GetAddressBytes();
        int fullBytes = prefix / 8;
        int remainingBits = prefix % 8;
        for (int i = 0; i < fullBytes; i++)
        {
            if (networkBytes[i] != addressBytes[i])
            {
                return false;
            }
        }
        if (remainingBits == 0)
        {
            return true;
        }
        int mask = 0xFF << (8 - remainingBits);
        return (networkBytes[fullBytes] & mask) == (addressBytes[fullBytes] & mask);
    }

    public static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] bytes = address.GetAddressBytes();
            return bytes[0] == 10 ||
                bytes[0] == 127 ||
                (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168) ||
                (bytes[0] == 169 && bytes[1] == 254);
        }
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || IPAddress.IsLoopback(address);
    }
}
