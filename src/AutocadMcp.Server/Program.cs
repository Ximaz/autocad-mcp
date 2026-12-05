using AutocadMcp.Server;
using AutocadMcp.Shared;
using Microsoft.Extensions.DependencyInjection;

var folder = Environment.GetEnvironmentVariable("AUTOCAD_MCP_LOG_DIR");
var log = new LogFile(
    "server",
    string.IsNullOrEmpty(folder) ? LogFile.DefaultFolder : folder,
    Environment.ProcessId,
    TimeProvider.System,
    UserParts.Current);

await ServerHost.RunAsync(log, server => server.WithStdioServerTransport());
return 0;
