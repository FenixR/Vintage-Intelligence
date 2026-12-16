using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VSModToolkit.Core;
using VSModToolkit.Core.Tools;

var builder = Host.CreateApplicationBuilder(args);

// Route all logs to stderr so stdout remains pure MCP JSON-RPC.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

builder.Services.AddVsModToolkitCore();
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly(typeof(InstallTools).Assembly);

await builder.Build().RunAsync();
