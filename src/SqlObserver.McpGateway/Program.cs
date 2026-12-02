using SqlObserver.McpGateway;

await GatewayHost.Build(WebApplication.CreateBuilder(args)).RunAsync().ConfigureAwait(false);
