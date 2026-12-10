namespace LanFileServer;

/// <summary>
/// 集中管理安装目录、配置目录、证书目录和当前可执行文件路径。
/// </summary>
public static class AppPaths
{
#if WINDOWS
    internal static bool DesktopIntegration => true;
#else
    internal static bool DesktopIntegration => false;
#endif
    internal static string AdministratorName => DesktopIntegration ? "Windows 管理员" : "服务端管理员";

    /// <summary>Windows 服务注册时使用的服务名。</summary>
    public const string ServiceName = "LanFileServer";

    /// <summary>Windows 服务管理器里显示的服务名称。</summary>
    public const string DisplayName = "LanFileServer 局域网安全文件服务";

    /// <summary>没有保存配置时使用的默认 HTTP 端口。</summary>
    public const int DefaultPort = 5000;

    /// <summary>没有保存配置时使用的默认 HTTPS 端口。</summary>
    public const int DefaultHttpsPort = 5443;

    /// <summary>安装后用于保存运行数据的 ProgramData 根目录。</summary>
    public static string InstallRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LanFileServer");

    /// <summary>
    /// 获取运行配置目录；如果设置了 LANFILESERVER_CONFIG_DIR，会优先使用该目录。
    /// </summary>
    public static string ConfigDirectory
    {
        get
        {
            string? overrideDir = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");
#if !WINDOWS
            return PortableState.DirectoryPath(overrideDir);
#else
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                Directory.CreateDirectory(overrideDir);
                return overrideDir;
            }

            string programData = Path.Combine(InstallRoot, "Config");
            try
            {
                Directory.CreateDirectory(programData);
                return programData;
            }
            catch
            {
                string fallback = AppContext.BaseDirectory;
                Directory.CreateDirectory(fallback);
                return fallback;
            }
#endif
        }
    }

    /// <summary>保存 JSON 配置文件的完整路径。</summary>
    public static string ConfigPath => Path.Combine(ConfigDirectory, "lanfileserver.config.json");

    /// <summary>保存 HTTPS 证书文件的目录。</summary>
    public static string CertificateDirectory
    {
        get
        {
            string path = Path.Combine(ConfigDirectory, "certificates");
            Directory.CreateDirectory(path);
            return path;
        }
    }

    /// <summary>默认自签名 HTTPS 证书的 PFX 文件路径。</summary>
    public static string SelfSignedCertificatePath => Path.Combine(CertificateDirectory, "lanfileserver-selfsigned.pfx");

    /// <summary>当前可执行文件路径，用于注册服务或重新以管理员权限启动。</summary>
    public static string CurrentExePath =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LanFileServer.exe");
}
