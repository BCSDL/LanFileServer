using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace LanFileServer;

/// <summary>可选企业网关验证：网关签发的访问令牌不能代替本机设备授权。</summary>
internal sealed record EnterpriseIdentity(string Issuer, string Audience)
{
    internal const string Scheme = "LfsGateway";
    internal const string Header = "X-LFS-Identity";

    internal static EnterpriseIdentity? Parse(string? issuer, string? audience)
    {
        if (issuer == null && audience == null)
        {
            return null;
        }
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(audience))
        {
            throw new InvalidOperationException("企业身份配置不完整。需要 HTTPS 签发方及独立 API 受众。");
        }
        return new EnterpriseIdentity(issuer, audience);
    }

    internal void Configure(IServiceCollection services)
    {
        services.AddSingleton(this);
        services.AddAuthentication().AddJwtBearer(Scheme, options =>
        {
            options.Authority = Issuer;
            options.Audience = Audience;
            options.RequireHttpsMetadata = true;
            options.MapInboundClaims = false;
            options.SaveToken = false;
            options.IncludeErrorDetails = false;
            options.BackchannelHttpHandler = new HttpClientHandler { AllowAutoRedirect = false };
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256 },
                ClockSkew = TimeSpan.FromSeconds(30)
            };
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var value = context.Request.Headers[Header];
                    if (value.Count != 1 || string.IsNullOrWhiteSpace(value[0]))
                    {
                        context.NoResult();
                    }
                    else
                    {
                        context.Token = value[0];
                    }
                    return Task.CompletedTask;
                }
            };
        });
    }

    internal bool Matches(AuthContext auth, System.Security.Claims.ClaimsPrincipal? principal)
    {
        if (auth.Client is not { Account.Length: > 0 } client || principal?.Identity?.IsAuthenticated != true)
        {
            return false;
        }
        return principal.FindFirst("iss")?.Value == Issuer &&
            principal.FindAll("sub").Select(c => c.Value).SequenceEqual(new[] { client.Account });
    }

    internal async Task<bool> AllowsAsync(HttpContext context, ServerStore store)
    {
        var request = context.Request;
        if (!request.Path.StartsWithSegments("/api") || request.Path.StartsWithSegments("/api/admin") ||
            request.Path.StartsWithSegments("/api/pair") || request.Path.Equals("/api/device") || request.Path.Equals("/api/ping"))
        {
            return true;
        }
        var auth = store.Authenticate(request);
        if (auth.IsAdmin)
        {
            return true;
        }
        if (!request.IsHttps || auth.Client == null || !request.Headers.ContainsKey(Header))
        {
            return false;
        }
        var result = await context.AuthenticateAsync(Scheme);
        return result.Succeeded && Matches(auth, result.Principal);
    }
}
