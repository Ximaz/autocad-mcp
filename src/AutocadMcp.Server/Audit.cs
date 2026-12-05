using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Shared;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>
/// Records every tool call in the audit log (SRV-08), as JSON Lines in AUTOCAD_MCP_AUDIT_DIR: a
/// "started" line before the call, so that a crash still leaves a trace, and a "finished" line
/// after it. Never on stdout.
/// </summary>
/// <remarks>
/// One file per day (UTC, like the times) and per server process, like the logs: several servers
/// can run at once, one per OpenCode window, and their lines could mix in a shared file.
/// </remarks>
/// <param name="settings">The audit settings (SRV-09).</param>
/// <param name="log">Gets the problems, but never the arguments.</param>
/// <param name="time">Gives the times and durations.</param>
/// <param name="serverVersion">In each "started" line.</param>
/// <param name="processId">In the file names.</param>
internal sealed class Audit(Settings settings, LogFile log, TimeProvider time, string serverVersion, int processId)
{
    /// <summary>Longer arguments are cut. Their hash is always of all of them.</summary>
    public const int MaxArgumentBytes = 2 * 1024;

    private const string Fix = "To fix this, make the folder writable, or set AUTOCAD_MCP_AUDIT_DIR to a folder that is.";

    // The drawings that the plugin used during the current call.
    private static readonly AsyncLocal<List<string>?> Drawings = new();

    private readonly object gate = new();

    /// <summary>Call it with each answer of the plugin, so that the "finished" line names the call's drawings.</summary>
    public static void Used(Response response)
    {
        if (response.Drawing is { } drawing && Drawings.Value is { } drawings && !drawings.Contains(drawing))
        {
            drawings.Add(drawing);
        }
    }

    /// <summary>
    /// Checks that the folder can be written, then deletes the files older than
    /// AUTOCAD_MCP_AUDIT_DAYS. The server runs anyway: each call checks again.
    /// </summary>
    /// <returns>The problem, already in the log, or null.</returns>
    [SuppressMessage("Design", "CA1031", Justification = "Any failure is reported, and the server keeps running.")]
    public string? Start()
    {
        try
        {
            Directory.CreateDirectory(settings.AuditFolder);

            // Writes nothing: the file is deleted when it closes.
            using (File.Create(Path.Combine(settings.AuditFolder, $"check-{processId}.tmp"), 1, FileOptions.DeleteOnClose))
            {
            }
        }
        catch (Exception e)
        {
            var problem = Problem(e) + (settings.AuditRequired
                ? " Until it can, write tools are refused (AUTOCAD_MCP_AUDIT=required). "
                : " Write tools run without it (AUTOCAD_MCP_AUDIT=warn). ") + Fix;
            log.Write(problem);
            return problem;
        }

        try
        {
            var oldest = time.GetUtcNow().UtcDateTime - TimeSpan.FromDays(settings.AuditDays);
            foreach (var file in Directory.EnumerateFiles(settings.AuditFolder, "audit-*.jsonl"))
            {
                if (File.GetLastWriteTimeUtc(file) < oldest)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception e)
        {
            log.Write($"Could not delete the old audit files: {e.GetType().Name}: {e.Message}");
        }

        return null;
    }

    /// <summary>
    /// Records the call. If its "started" line can't be written, a write tool is refused with
    /// <see cref="ToolErrors.AuditUnavailable"/> when the audit is required. Any other call
    /// that runs without a complete record gets a warning.
    /// </summary>
    /// <param name="plugin">Gives the plugin's version.</param>
    /// <param name="next">Runs the tool, with the other filters.</param>
    public McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        PipeClient plugin, McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            var tool = request.Params?.Name;
            var call = Guid.NewGuid().ToString("N");
            var arguments = JsonSerializer.SerializeToUtf8Bytes(
                request.Params?.Arguments ?? new Dictionary<string, JsonElement>(), ToolCatalogue.SerializerOptions);
            var started = Write(new JsonObject
            {
                ["time"] = null,
                ["event"] = "started",
                ["call"] = call,
                ["tool"] = tool,
                ["arguments"] = Cut(arguments),
                ["argumentsBytes"] = arguments.Length,
                ["argumentsSha256"] = Convert.ToHexStringLower(SHA256.HashData(arguments)),
                ["server"] = serverVersion,
            });
            if (started is not null
                && settings.AuditRequired
                && request.MatchedPrimitive is McpServerTool { ProtocolTool.Annotations.ReadOnlyHint: not true })
            {
                log.Write($"{tool} refused: {started}");
                return ToolErrors.ToResult(ToolErrors.AuditUnavailable, $"{started} {Fix}", null);
            }

            List<string> drawings = [];
            Drawings.Value = drawings;
            var start = time.GetTimestamp();
            CallToolResult result;
            try
            {
                result = await next(request, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Finish("cancelled", null);
                throw;
            }
            catch (McpProtocolException e)
            {
                Finish(JsonNamingPolicy.SnakeCaseLower.ConvertName(e.ErrorCode.ToString()), null);
                throw;
            }

            // MCP sends no answer to a cancelled call, but its result says how far it got.
            var outcome = cancellationToken.IsCancellationRequested ? "cancelled"
                : result.IsError == true ? result.Meta?[ToolErrors.MetaKey]?["code"]?.GetValue<string>() ?? ToolErrors.InternalError
                : "ok";
            var finished = Finish(outcome, result);
            if ((started ?? finished) is { } problem)
            {
                Results.AddWarnings(result, [$"This call isn't fully recorded in the audit log. {problem}"]);
            }

            return result;

            string? Finish(string end, CallToolResult? answer)
            {
                var written = Write(new JsonObject
                {
                    ["time"] = null,
                    ["event"] = "finished",
                    ["call"] = call,
                    ["tool"] = tool,
                    ["outcome"] = end,
                    ["durationMs"] = (long)time.GetElapsedTime(start).TotalMilliseconds,
                    ["drawings"] = drawings.Count > 0 ? new JsonArray([.. drawings.Select(name => JsonValue.Create(name))]) : null,
                    ["items"] = Items(answer),
                    ["plugin"] = plugin.PluginVersion,
                });
                if ((started ?? written) is { } missing)
                {
                    log.Write($"{tool} call {call} isn't fully recorded in the audit log. {missing}");
                }

                return written;
            }
        };

    // The counts of a batch (SRV-06's summary), in its result or in its error's details.
    private static JsonObject? Items(CallToolResult? result)
    {
        var source = result?.IsError == true
            ? result.Meta?[ToolErrors.MetaKey]?["details"]
            : result?.StructuredContent is { ValueKind: JsonValueKind.Object } content ? JsonObject.Create(content) : null;
        if (source is not JsonObject counts || counts["total"] is null)
        {
            return null;
        }

        var items = new JsonObject();
        foreach (var name in (ReadOnlySpan<string>)["total", "ok", "failed", "skipped"])
        {
            if (counts[name] is JsonValue value && value.TryGetValue<int>(out var count))
            {
                items[name] = count;
            }
        }

        return items;
    }

    // At most MaxArgumentBytes of UTF-8, without cutting a character in two.
    private static string Cut(byte[] text)
    {
        var length = Math.Min(text.Length, MaxArgumentBytes);
        while (length < text.Length && (text[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return Encoding.UTF8.GetString(text, 0, length);
    }

    /// <returns>The problem, or null if the line was written.</returns>
    [SuppressMessage("Design", "CA1031", Justification = "Any failure means that the line is missing, which the caller reports.")]
    private string? Write(JsonObject line)
    {
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            line["time"] = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var text = line.ToJsonString(ToolCatalogue.SerializerOptions) + "\n";
            lock (gate)
            {
                Directory.CreateDirectory(settings.AuditFolder);
                File.AppendAllText(
                    Path.Combine(settings.AuditFolder, string.Create(CultureInfo.InvariantCulture, $"audit-{now:yyyyMMdd}-{processId}.jsonl")),
                    text);
            }

            return null;
        }
        catch (Exception e)
        {
            return Problem(e);
        }
    }

    private string Problem(Exception e) => $"The audit log can't be written in {settings.AuditFolder}: {e.Message}";
}
