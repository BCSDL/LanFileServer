namespace LanFileServer;

/// <summary>
/// Centralizes install, configuration, and executable paths used by the desktop UI and Windows service.
/// </summary>
public static class AppPaths
{
    /// <summary>The Windows service name registered by the installer.</summary>
    public const string ServiceName = "LanFileServer";

    /// <summary>The display name shown in Windows Services.</summary>
    public const string DisplayName = "LanFileServer 局域网安全文件服务";

    /// <summary>The default HTTP port used when no saved configuration exists.</summary>
    public const int DefaultPort = 5000;

    /// <summary>The ProgramData folder where installed app data is stored.</summary>
    public static string InstallRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LanFileServer");

    /// <summary>
    /// Gets the directory that stores runtime configuration, honoring LANFILESERVER_CONFIG_DIR when set.
    /// </summary>
    public static string ConfigDirectory
    {
        get
        {
            string? overrideDir = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");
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
        }
    }

    /// <summary>The full path to the persisted JSON configuration file.</summary>
    public static string ConfigPath => Path.Combine(ConfigDirectory, "lanfileserver.config.json");

    /// <summary>The current executable path used for service registration and relaunching elevated commands.</summary>
    public static string CurrentExePath =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LanFileServer.exe");
}
