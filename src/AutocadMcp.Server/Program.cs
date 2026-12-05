using AutocadMcp.Server;
using AutocadMcp.Shared;
using Microsoft.Extensions.DependencyInjection;

Settings settings;
try
{
    settings = Settings.Read(Environment.GetEnvironmentVariable);
}
catch (FormatException e)
{
    // Before the log, whose folder can be the invalid setting. OpenCode keeps stderr in its logs.
    await Console.Error.WriteLineAsync($"{e.Message} The autocad-mcp server did not start.");
    return 2;
}

var log = new LogFile("server", settings.LogFolder, Environment.ProcessId, TimeProvider.System, UserParts.Current);

await ServerHost.RunAsync(log, server => server.WithStdioServerTransport(), settings: settings);
return 0;
