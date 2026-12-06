using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutocadMcp.Protocol;
using AutocadMcp.Shared;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>Turns failures into results that the model can understand and act on.</summary>
/// <remarks>
/// For an error, OpenCode only gives the model the text, so the text must say everything.
/// The code is for programs. It is in _meta, not in structuredContent, which must match the
/// tool's output schema. If it doesn't, even for an error, clients that use the TypeScript SDK
/// 1.x replace the whole result with an error of their own.
/// </remarks>
internal static partial class ToolErrors
{
    public const string ValidationFailed = "validation_failed";
    public const string ReadOnlyMode = "readonly_mode";
    public const string AuditUnavailable = "audit_unavailable";
    public const string NoDrawing = "no_drawing";
    public const string InternalError = "internal_error";

    public const string MetaKey = "io.github.ximaz.autocad-mcp/error";

    // After these errors, the request may have run. Just trying again could change the drawing twice.
    private const string CheckFirst = "Check the drawing before trying again, so that nothing is done twice.";

    // What went wrong ({0} is the error's message), then what to do.
    private static readonly Dictionary<string, string> Templates = new(StringComparer.Ordinal)
    {
        // The request did not run.
        [NameOf(ErrorCode.VersionMismatch)] = "{0} Only the user can fix this, so tell them.",
        [NameOf(ErrorCode.NotReady)] = "{0} Only the user can fix this, so tell them.",
        [NameOf(ErrorCode.Busy)] =
            "{0} Try again later. If it is still busy, ask the user to finish the command or close the dialog.",
        [NameOf(ErrorCode.InvalidArguments)] = "{0} Correct the arguments, then try again.",
        [NameOf(ErrorCode.UnknownMethod)] =
            "The AutoCAD plugin is older than this server. Ask the user to install both from the same release.",
        [ValidationFailed] = "{0} Correct the arguments, then try again.",
        [ReadOnlyMode] =
            "This server is in read-only mode, so nothing was changed. Only the user can turn it off, so tell them.",
        [AuditUnavailable] = "{0} Nothing was changed. Only the user can fix this, so tell them.",

        // SRV-12: a new drawing by default, so the user's drawings are only used when they ask.
        [NoDrawing] =
            "{0} If the user named a drawing that is open in AutoCAD, or asked for the one selected there, "
            + "call use_drawing with its name or \"selected\". If they asked to open a file, call open_drawing. "
            + "Otherwise, call new_drawing, unless you worked in a drawing earlier in this conversation: then ask "
            + "the user whether to continue in it.",
        [NameOf(ErrorCode.DrawingClosed)] =
            "{0} Ask the user which drawing to use now, then call use_drawing, or open_drawing for a file.",

        // The request may have run.
        [NameOf(ErrorCode.ConnectionLost)] = "{0} " + CheckFirst,
        [NameOf(ErrorCode.Timeout)] = "{0} " + CheckFirst,
        [NameOf(ErrorCode.Cancelled)] = "{0} " + CheckFirst,
        [NameOf(ErrorCode.NotFound)] = "{0} Check the names and handles. " + CheckFirst,
        [NameOf(ErrorCode.FrameTooLarge)] = "{0} Use less data at a time. " + CheckFirst,
        [NameOf(ErrorCode.HandlerFailed)] = "AutoCAD could not finish this: {0} " + CheckFirst,
        [InternalError] = "This server had an unexpected error, and its log has the details. " + CheckFirst,
    };

    public static IEnumerable<string> Codes => Templates.Keys;

    /// <summary>The code's name in JSON.</summary>
    public static string NameOf(ErrorCode code) => JsonNamingPolicy.SnakeCaseLower.ConvertName(code.ToString());

    public static CallToolResult ToResult(string code, string message, JsonElement? details)
    {
        // An unknown code is a mistake in this server. It must not hide the error.
        var template = Templates.GetValueOrDefault(code, Templates[InternalError]);
        var cleaned = Clean(message);
        var error = new JsonObject { ["code"] = code, ["message"] = cleaned };
        if (details is { } value)
        {
            error["details"] = JsonNode.Parse(value.GetRawText());
        }

        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = string.Format(CultureInfo.InvariantCulture, template, cleaned) }],
            Meta = new JsonObject { [MetaKey] = error },
        };
    }

    /// <summary>
    /// Makes a tool's exceptions into results. The others keep their usual meaning: a cancelled
    /// call has no result, and an unknown tool is a JSON-RPC error.
    /// </summary>
    /// <param name="log">
    /// Gets the exceptions' types and stack traces, but not their messages: these can contain
    /// arguments or drawing content.
    /// </param>
    /// <param name="next">Runs the tool.</param>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        LogFile log, McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            try
            {
                return await next(request, cancellationToken);
            }
            catch (ToolException e)
            {
                var type = ExceptionType().Match(e.Message);
                log.Write($"{request.Params?.Name} failed: {e.Code} {type.Groups["type"].Value}".TrimEnd());
                return ToResult(e.Code, e.Message, e.Details);
            }
            catch (Exception e) when (e is not McpProtocolException
                && !(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                log.Write($"{request.Params?.Name} failed: {ExceptionText.ForLog(e)}");

                return ToResult(InternalError, "Unexpected error.", null);
            }
        };

    // One line that ends with a full stop, without .NET's exception types.
    private static string Clean(string message)
    {
        var text = DefaultMessage().Replace(ExceptionType().Replace(message, ""), "Unexpected error.");
        text = text.ReplaceLineEndings(" ").Trim();
        return text switch
        {
            "" => "Unexpected error.",
            [.., '.' or '!' or '?'] => text,
            _ => text + ".",
        };
    }

    // The plugin's unexpected errors start with the exception's type.
    [GeneratedRegex(@"^(?<type>\w*Exception)(`\d+)?: ")]
    private static partial Regex ExceptionType();

    // .NET's message for an exception that has none.
    [GeneratedRegex(@"Exception of type '[^']*' was thrown\.?")]
    private static partial Regex DefaultMessage();
}
