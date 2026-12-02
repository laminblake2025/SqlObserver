using SqlObserver.Collector;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
if (OperatingSystem.IsWindows())
{
    builder.Services.AddWindowsService(options => options.ServiceName = "SqlObserver Collector");
}
else
{
    builder.Logging.AddJsonConsole();
}
builder.Services.AddSqlObserverCollectorRuntime(builder.Configuration, builder.Environment);

IHost host = builder.Build();
if (builder.Configuration.GetValue<bool>("SqlObserver:RequireCurrentSchema"))
    await SqlObserver.Infrastructure.PostgreSql.PostgreSqlStartupSchema.RequireCurrentAsync(
        builder.Configuration.GetConnectionString("SqlObserverRepository"), host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
await host.RunAsync();
