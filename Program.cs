using LanFileServer;
using Microsoft.Extensions.Hosting.WindowsServices;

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
var store = new ServerStore(builder.Environment.ContentRootPath);

builder.ConfigureLanFileServer(store);

var app = builder.Build();

app.UseForwardedHeaders();
app.UseRouting();
app.UseDeploymentSecurity(store);
app.UseCors(LanFileServerEndpoints.CorsPolicyName);
app.LogStartupInfo(store);
app.MapLanFileServerEndpoints();
app.Run();
