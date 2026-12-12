using LanFileServer;
using Microsoft.Extensions.Hosting.WindowsServices;

if (args is ["--check-storage"])
{
    AuditLogStore.CheckDeployment();
    return;
}

if (DesktopLauncher.TryHandle(args))
{
    return;
}

var options = new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService()
        ? AppContext.BaseDirectory
        : default
};

var builder = WebApplication.CreateBuilder(options);
builder.Host.UseWindowsService();
var store = new ServerStore(builder.Environment.ContentRootPath);

builder.BuildLanFileServer(store).Run();
