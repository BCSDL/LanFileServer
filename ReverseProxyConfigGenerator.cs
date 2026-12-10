using System.Text;

namespace LanFileServer;

/// <summary>为管理员生成经过安全收口的 Caddy、Nginx 或 IIS 反向代理模板。</summary>
public static class ReverseProxyConfigGenerator
{
    /// <summary>根据已保存的公网地址和代理类型生成可复制的配置。</summary>
    public static string Generate(ServerConfig config)
    {
        NetworkSecurityConfig security = config.NetworkSecurity;
        if (security.DeploymentMode != DeploymentModes.ReverseProxy)
        {
            return "当前不是反向代理模式。";
        }
        if (!Uri.TryCreate(security.PublicHttpsBaseUrl, UriKind.Absolute, out Uri? uri))
        {
            return "请先填写有效的 HTTPS 公网基础地址。";
        }

        return security.ReverseProxyProvider switch
        {
            ReverseProxyProviders.Nginx => Nginx(uri, config.Port, security.MaxUploadBytes),
            ReverseProxyProviders.Iis => Iis(uri, config.Port, security.MaxUploadBytes),
            ReverseProxyProviders.Custom => Custom(uri, config.Port),
            _ => Caddy(uri, config.Port)
        };
    }

    private static string Caddy(Uri uri, int backendPort)
    {
        string siteAddress = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        return $$"""
        {{siteAddress}} {
            @admin path /admin /admin/* /api/admin /api/admin/*
            respond @admin 403

            reverse_proxy 127.0.0.1:{{backendPort}} {
                flush_interval -1
            }
        }
        """;
    }

    private static string Nginx(Uri uri, int backendPort, long maxUploadBytes)
    {
        long maxMegabytes = Math.Max(1, (long)Math.Ceiling(maxUploadBytes / 1024d / 1024d));
        return $$"""
        server {
            listen {{uri.Port}} ssl;
            server_name {{uri.Host}};

            ssl_certificate     C:/path/to/fullchain.pem;
            ssl_certificate_key C:/path/to/private-key.pem;
            ssl_protocols TLSv1.2 TLSv1.3;
            client_max_body_size {{maxMegabytes}}m;

            location ~ ^/(admin|api/admin)(/|$) { return 403; }

            location / {
                proxy_pass http://127.0.0.1:{{backendPort}};
                proxy_http_version 1.1;
                proxy_set_header Host $host;
                proxy_set_header X-Forwarded-For $remote_addr;
                proxy_set_header X-Forwarded-Proto https;
                proxy_request_buffering off;
                proxy_buffering off;
                proxy_read_timeout 3600s;
                proxy_send_timeout 3600s;
            }
        }
        """;
    }

    private static string Iis(Uri uri, int backendPort, long maxUploadBytes)
    {
        return $$"""
        <!-- 需要 IIS URL Rewrite 与 ARR，并在站点绑定 {{uri.Host}} 的 HTTPS 证书。 -->
        <configuration>
          <system.webServer>
            <security><requestFiltering><requestLimits maxAllowedContentLength="{{maxUploadBytes}}" /></requestFiltering></security>
            <rewrite>
              <rules>
                <rule name="Block LanFileServer admin" stopProcessing="true">
                  <match url="^(admin|api/admin)(/.*)?$" />
                  <action type="CustomResponse" statusCode="403" statusReason="Forbidden" />
                </rule>
                <rule name="LanFileServer reverse proxy" stopProcessing="true">
                  <match url="(.*)" />
                  <action type="Rewrite" url="http://127.0.0.1:{{backendPort}}/{R:1}" />
                  <serverVariables>
                    <set name="HTTP_X_FORWARDED_PROTO" value="https" />
                  </serverVariables>
                </rule>
              </rules>
            </rewrite>
          </system.webServer>
        </configuration>
        """;
    }

    private static string Custom(Uri uri, int backendPort)
    {
        var text = new StringBuilder();
        text.AppendLine($"公网入口: https://{uri.Host}:443");
        text.AppendLine($"后端地址: http://127.0.0.1:{backendPort}");
        text.AppendLine("必须覆盖并重新写入 X-Forwarded-For 与 X-Forwarded-Proto，不得透传客户端伪造值。");
        text.AppendLine("必须禁止公网访问 /admin、/admin/*、/api/admin 和 /api/admin/*。");
        text.AppendLine("SSE 路径需要关闭响应缓冲；大文件上传下载需要流式转发和合理超时。");
        text.AppendLine("只允许公网访问 443，LanFileServer 后端端口不得加入公网防火墙规则。");
        return text.ToString();
    }
}
