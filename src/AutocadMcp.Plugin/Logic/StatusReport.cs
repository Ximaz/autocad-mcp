using System.Globalization;
using System.Text;
using System.Text.Json;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>
/// What MCPSTATUS shows (PLG-06): the plugin's state, and the last requests that failed, with
/// the errors that were sent to the server. Several threads can record failures at once.
/// </summary>
/// <param name="time">Gives the local time of each failure.</param>
/// <param name="hidden">
/// Replaced everywhere in the report, in this order, so that it can be pasted in a public issue:
/// the user's SID (in the pipe name), and the folders that contain the user's name.
/// </param>
internal sealed class StatusReport(TimeProvider time, params (string Part, string Shown)[] hidden)
{
    public const int MaxErrors = 5;

    /// <summary>Longer error messages are cut, so that each error stays short.</summary>
    public const int MaxMessageLength = 200;

    private readonly object gate = new();
    private readonly Queue<string> errors = new();

    /// <summary>
    /// Returns the request's response, after remembering it if it is an error. Call it on a
    /// background thread, like the pipe host's handler.
    /// </summary>
    public async Task<Response> WatchAsync(Request request, Task<Response> running)
    {
        var response = await running;
        if (response.Error is { } error)
        {
            var message = error.Message.ReplaceLineEndings(" ");
            message = message.Length > MaxMessageLength ? message[..MaxMessageLength] + " (cut)" : message;
            var code = JsonNamingPolicy.SnakeCaseLower.ConvertName(error.Code.ToString());
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{time.GetLocalNow():yyyy-MM-dd HH:mm:ss}  request {request.Id} ({request.Method}): {code}: {message}");
            lock (gate)
            {
                errors.Enqueue(line);
                if (errors.Count > MaxErrors)
                {
                    errors.Dequeue();
                }
            }
        }

        return response;
    }

    /// <summary>The report, newest failure first. Numbers and dates are the same in every language.</summary>
    public string Text(string pluginVersion, string pipeName, int clients, int requests, string logFile)
    {
        string[] recent;
        lock (gate)
        {
            recent = [.. errors.Reverse()];
        }

        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"autocad-mcp plugin {pluginVersion}, protocol {Handshake.ProtocolVersion}\n")
            .Append(CultureInfo.InvariantCulture, $"Pipe: {pipeName}\n")
            .Append(CultureInfo.InvariantCulture, $"Connected servers: {clients} (at most {PipeHost.MaxConnections})\n")
            .Append(CultureInfo.InvariantCulture, $"Requests waiting or running: {requests}\n")
            .Append(recent.Length == 0 ? "Last failed requests: none\n" : "Last failed requests, newest first:\n");
        foreach (var line in recent)
        {
            text.Append("  ").Append(line).Append('\n');
        }

        var report = text.Append("Log file: ").Append(logFile).ToString();
        foreach (var (part, shown) in hidden)
        {
            report = part.Length == 0 ? report : report.Replace(part, shown, StringComparison.OrdinalIgnoreCase);
        }

        return report;
    }
}
