using System.Text.Json;
using AutocadMcp.Protocol;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>How tools use AutoCAD, through the plugin.</summary>
internal static class Autocad
{
    /// <summary>
    /// Runs one of the plugin's methods. Connects first if needed: the server starts without
    /// AutoCAD, and reconnects after losing it. Never sends the request twice.
    /// </summary>
    /// <param name="server">The tool's own parameter, which the SDK fills in.</param>
    /// <param name="method">If the plugin doesn't have it, it answers that it is older than this server.</param>
    /// <param name="parameters">A JSON object.</param>
    /// <param name="timeoutMs">For the whole request, including connecting.</param>
    /// <param name="cancellationToken">The tool's token.</param>
    /// <returns>The plugin's result.</returns>
    /// <exception cref="ToolException">The plugin's error, or the connection's.</exception>
    public static async Task<JsonElement> RunAsync(
        McpServer server, string method, JsonElement parameters, int timeoutMs, CancellationToken cancellationToken)
    {
        var plugin = server.Services!.GetRequiredService<PipeClient>();
        var response = await plugin.SendAsync(method, parameters, timeoutMs, progress: null, cancellationToken);

        // A cancelled call has no result.
        cancellationToken.ThrowIfCancellationRequested();
        return response.Error is { } error
            ? throw new ToolException(error)
            : response.Result ?? throw new InvalidOperationException("The plugin's answer has no result.");
    }
}
