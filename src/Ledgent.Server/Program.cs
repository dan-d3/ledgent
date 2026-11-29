using Ledgent.Core;
using Ledgent.Core.Storage;
using Ledgent.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// stdio transport: stdout carries the MCP protocol, so anything written there corrupts
// the stream. Every log line goes to stderr.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

var storeRoot = LedgentHost.ResolveStoreRoot();
var principal = LedgentHost.ResolvePrincipal();

builder.Services.AddSingleton(_ => LedgerStore.Open(storeRoot));
builder.Services.AddSingleton(services =>
    new Ledger(services.GetRequiredService<LedgerStore>(), principal));
builder.Services.AddSingleton<LedgentTools>();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new() { Name = "ledgent", Version = "0.1.0-alpha" };
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

var host = builder.Build();

host.Services.GetRequiredService<ILoggerFactory>()
    .CreateLogger("ledgent")
    .LogInformation(
        "Ledgent L1 (local). Store: {StoreRoot}. Principal: {PrincipalId} (unverified). "
            + "Personal entries never leave this machine.",
        storeRoot,
        principal.Id);

await host.RunAsync();
