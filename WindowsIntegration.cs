using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace LanFileServer;

/// <summary>
/// Handles Windows-specific service registration, elevation, startup, and Explorer context-menu integration.
/// </summary>
public static class WindowsIntegration
{
    private const string FirewallHttpRuleName = "LanFileServer HTTP";
    private const string FirewallHttpsRuleName = "LanFileServer HTTPS";
    private const string FirewallDiscoveryRuleName = "LanFileServer Discovery UDP";

    /// <summary>Indicates whether the current runtime is Windows.</summary>
    public static bool IsWindows => OperatingSystem.IsWindows();

    /// <summary>Returns true when the current process is running with administrator privileges.</summary>
    public static bool IsAdministrator()
    {
        if (!IsWindows)
        {
            return false;
        }

        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Relaunches the current executable through UAC with the supplied command-line arguments.</summary>
    public static void RelaunchElevated(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = AppPaths.CurrentExePath,
            UseShellExecute = true,
            Verb = "runas"
        };

        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        Process.Start(psi);
    }

    /// <summary>Installs or updates the Windows service and registers the Explorer right-click share menu.</summary>
    public static void InstallServiceAndContextMenu()
    {
        if (!IsAdministrator())
        {
            RelaunchElevated("--install");
            return;
        }

        Directory.CreateDirectory(AppPaths.ConfigDirectory);

        var store = new ServerStore(AppContext.BaseDirectory);
        string exe = AppPaths.CurrentExePath;
        string binPath = $"\"{exe}\" --service";

        RunSc("stop", AppPaths.ServiceName);
        int queryExit = RunSc("query", AppPaths.ServiceName);
        if (queryExit == 0)
        {
            RunSc("config", AppPaths.ServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", AppPaths.DisplayName);
        }
        else
        {
            RunSc("create", AppPaths.ServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", AppPaths.DisplayName);
        }

        RunSc("description", AppPaths.ServiceName, "局域网多设备安全文件访问后端服务");
        NetworkSecurityConfig security = store.Snapshot().NetworkSecurity;
        RegisterFirewallRules(exe, store.Port, store.IsHttpEnabled, store.HttpsPort, store.IsHttpsEnabled, security.DeploymentMode);
        RegisterContextMenu(exe);
        RegisterUrlProtocol(exe);
        RunSc("start", AppPaths.ServiceName);
    }

    /// <summary>Stops and removes the Windows service and unregisters Explorer right-click menu entries.</summary>
    public static void UninstallServiceAndContextMenu()
    {
        if (!IsAdministrator())
        {
            RelaunchElevated("--uninstall");
            return;
        }

        RunSc("stop", AppPaths.ServiceName);
        RunSc("delete", AppPaths.ServiceName);
        UnregisterContextMenu();
        UnregisterUrlProtocol();
        UnregisterFirewallRules();
    }

    /// <summary>Checks whether the LanFileServer Windows service is registered.</summary>
    public static bool IsServiceInstalled()
    {
        return RunSc("query", AppPaths.ServiceName) == 0;
    }

    /// <summary>Attempts to start the registered LanFileServer Windows service.</summary>
    public static bool StartService()
    {
        int queryExit = RunSc("query", AppPaths.ServiceName);
        if (queryExit != 0)
        {
            return false;
        }

        RunSc("start", AppPaths.ServiceName);
        return true;
    }

    private static int RunSc(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            process?.WaitForExit(8000);
            return process?.ExitCode ?? 1;
        }
        catch
        {
            return 1;
        }
    }

    private static int RunNetsh(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh.exe",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            process?.WaitForExit(8000);
            return process?.ExitCode ?? 1;
        }
        catch
        {
            return 1;
        }
    }

    private static void RegisterFirewallRules(
        string exe,
        int httpPort,
        bool httpEnabled,
        int httpsPort,
        bool httpsEnabled,
        string deploymentMode)
    {
        UnregisterFirewallRules();
        if (deploymentMode == DeploymentModes.Lan && httpEnabled)
        {
            RunNetsh(
                "advfirewall",
                "firewall",
                "add",
                "rule",
                $"name={FirewallHttpRuleName}",
                "dir=in",
                "action=allow",
                $"program={exe}",
                "enable=yes",
                "profile=any",
                "protocol=TCP",
                $"localport={httpPort}",
                "remoteip=localsubnet");
        }

        if (deploymentMode == DeploymentModes.Lan && httpsEnabled)
        {
            RunNetsh(
                "advfirewall",
                "firewall",
                "add",
                "rule",
                $"name={FirewallHttpsRuleName}",
                "dir=in",
                "action=allow",
                $"program={exe}",
                "enable=yes",
                "profile=any",
                "protocol=TCP",
                $"localport={httpsPort}",
                "remoteip=localsubnet");
        }

        if (deploymentMode == DeploymentModes.PublicDirect && httpsEnabled)
        {
            RunNetsh(
                "advfirewall",
                "firewall",
                "add",
                "rule",
                $"name={FirewallHttpsRuleName}",
                "dir=in",
                "action=allow",
                $"program={exe}",
                "enable=yes",
                "profile=any",
                "protocol=TCP",
                $"localport={httpsPort}",
                "remoteip=any");
        }

        RunNetsh(
            "advfirewall",
            "firewall",
            "add",
            "rule",
            $"name={FirewallDiscoveryRuleName}",
            "dir=in",
            "action=allow",
            $"program={exe}",
            "enable=yes",
            "profile=any",
            "protocol=UDP",
            $"localport={DiscoveryBroadcastService.BroadcastPort}",
            "remoteip=localsubnet");
    }

    private static void RegisterContextMenu(string exe)
    {
        RegisterContextMenuKey(@"Software\Classes\*\shell\LanFileServerTempShare", exe);
        RegisterContextMenuKey(@"Software\Classes\Directory\shell\LanFileServerTempShare", exe);
        RegisterContextMenuKey(@"Software\Classes\Folder\shell\LanFileServerTempShare", exe);
    }

    private static void RegisterContextMenuKey(string keyPath, string exe)
    {
        using RegistryKey key = Registry.LocalMachine.CreateSubKey(keyPath);
        key.SetValue("", "用 LanFileServer 临时分享");
        key.SetValue("Icon", exe);

        using RegistryKey command = key.CreateSubKey("command");
        command.SetValue("", $"\"{exe}\" --share \"%1\"");
    }

    private static void RegisterUrlProtocol(string exe)
    {
        using RegistryKey key = Registry.LocalMachine.CreateSubKey(@"Software\Classes\lanfileserver");
        key.SetValue("", "URL:LanFileServer Protocol");
        key.SetValue("URL Protocol", "");
        key.SetValue("Icon", exe);

        using RegistryKey command = key.CreateSubKey(@"shell\open\command");
        command.SetValue("", $"\"{exe}\" \"%1\"");
    }

    private static void UnregisterContextMenu()
    {
        Registry.LocalMachine.DeleteSubKeyTree(@"Software\Classes\*\shell\LanFileServerTempShare", throwOnMissingSubKey: false);
        Registry.LocalMachine.DeleteSubKeyTree(@"Software\Classes\Directory\shell\LanFileServerTempShare", throwOnMissingSubKey: false);
        Registry.LocalMachine.DeleteSubKeyTree(@"Software\Classes\Folder\shell\LanFileServerTempShare", throwOnMissingSubKey: false);
    }

    private static void UnregisterUrlProtocol()
    {
        Registry.LocalMachine.DeleteSubKeyTree(@"Software\Classes\lanfileserver", throwOnMissingSubKey: false);
    }

    private static void UnregisterFirewallRules()
    {
        RunNetsh("advfirewall", "firewall", "delete", "rule", $"name={FirewallHttpRuleName}");
        RunNetsh("advfirewall", "firewall", "delete", "rule", $"name={FirewallHttpsRuleName}");
        RunNetsh("advfirewall", "firewall", "delete", "rule", $"name={FirewallDiscoveryRuleName}");
        RunNetsh("advfirewall", "firewall", "delete", "rule", "name=LanFileServer");
    }
}
