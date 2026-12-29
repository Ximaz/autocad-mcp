using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>What clients learn before they use the tools.</summary>
/// <remarks>
/// The tool list never changes while the server runs. Read-only mode (SEC-02) is fixed at startup.
/// </remarks>
internal static class ToolCatalogue
{
    /// <summary>A short first version. LLM-02 improves it, within the 4,000-token budget.</summary>
    public const string Instructions =
        "Tools for the drawings open in AutoCAD on this computer. Each conversation works only in its own "
        + "drawing (see use_drawing). AutoCAD must be running, with the autocad-mcp plugin loaded. "
        + "When a tool fails, do what its message says.";

    // Not longer: a client that keeps the list between two server versions could use an old one.
    private static readonly TimeSpan CacheTime = TimeSpan.FromHours(1);

    // WithTools<T> has no option to disallow other properties, so tools are made one by one.
    private static readonly McpServerToolCreateOptions Options = new()
    {
        SchemaCreateOptions = new AIJsonSchemaCreateOptions
        {
            TransformOptions = new AIJsonSchemaTransformOptions
            {
                DisallowAdditionalProperties = true,

                // M.E.AI 10.11 gives an optional array's items the array's own "null", so null
                // names reached AutoCAD. No tool takes null items: Arguments now refuses them.
                TransformSchemaNode = static (context, node) =>
                {
                    if (context.IsCollectionElementSchema
                        && node["type"] is JsonArray types
                        && types.Select(type => type?.GetValue<string>()).Where(type => type != "null").ToList() is [var type])
                    {
                        node["type"] = type;
                    }

                    // An optional parameter can be left out: a null default says nothing more, and
                    // costs tokens (SRV-02).
                    if (node is JsonObject schema && schema.TryGetPropertyValue("default", out var value) && value is null)
                    {
                        schema.Remove("default");
                    }

                    return node;
                },
            },
        },

        SerializerOptions = ResultOptions(),
    };

    /// <summary>All the tools.</summary>
    public static IEnumerable<McpServerTool> Tools =>
    [
        Tool(typeof(BlockTools), nameof(BlockTools.ImportBlocks)),
        Tool(typeof(BlockTools), nameof(BlockTools.ListBlocks)),
        Tool(typeof(DrawingTools), nameof(DrawingTools.GetDrawingInfo)),
        Tool(typeof(DrawingTools), nameof(DrawingTools.NewDrawing)),
        Tool(typeof(DrawingTools), nameof(DrawingTools.OpenDrawing)),
        Tool(typeof(DrawingTools), nameof(DrawingTools.SaveCopy)),
        Tool(typeof(DrawingTools), nameof(DrawingTools.UseDrawing)),
        Tool(typeof(EntityTools), nameof(EntityTools.CreateEntities)),
        Tool(typeof(EntityTools), nameof(EntityTools.DeleteEntities)),
        Tool(typeof(EntityTools), nameof(EntityTools.GetEntities)),
        Tool(typeof(EntityTools), nameof(EntityTools.ModifyEntities)),
        Tool(typeof(EntityTools), nameof(EntityTools.QueryEntities)),
        Tool(typeof(LayerTools), nameof(LayerTools.ListLayers)),
        Tool(typeof(LayerTools), nameof(LayerTools.ManageLayers)),
    ];

    /// <summary>How the results are written as JSON.</summary>
    public static JsonSerializerOptions SerializerOptions => Options.SerializerOptions!;

    private static JsonSerializerOptions ResultOptions()
    {
        // The model reads the results as JSON text. By default, accented letters and "+" would be
        // written as \u00E9 and \u002B. Only what JSON requires is escaped: the text is never put in HTML.
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        // Before the SDK's converter for every enum, which would write NotFound, not not_found.
        options.Converters.Insert(0, new ErrorCodeConverter());
        return options;
    }

    /// <summary>A tool made from a method of the type, on the target if it isn't static.</summary>
    public static McpServerTool Tool(Type type, string method, object? target = null)
    {
        var tool = McpServerTool.Create(type.GetMethod(method)!, target, Options);
        if (tool.ProtocolTool.OutputSchema is { } schema)
        {
            tool.ProtocolTool.OutputSchema = Results.WithWarnings(schema);
        }

        return tool;
    }

    /// <summary>Sorts the tools by name, and lets clients cache the list.</summary>
    /// <param name="readOnly">Read-only mode: only the tools that only read.</param>
    /// <param name="next">Lists the tools.</param>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> List(
        bool readOnly, McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) => async (request, cancellationToken) =>
    {
        var result = await next(request, cancellationToken);

        // .NET doesn't promise any order for a class's methods.
        result.Tools = [.. result.Tools
            .Where(tool => !readOnly || tool.Annotations?.ReadOnlyHint == true)
            .OrderBy(tool => tool.Name, StringComparer.Ordinal)];

        // These fields are new in 2026-07-28, and older clients can refuse them. Versions are
        // dates, so they compare as text. The SDK has the same test, but it isn't public.
        var version = request.JsonRpcRequest.Context?.ProtocolVersion ?? request.Server.NegotiatedProtocolVersion;
        if (string.CompareOrdinal(version, "2026-07-28") >= 0)
        {
            result.TimeToLive = CacheTime;
            result.CacheScope = CacheScope.Public;
        }

        return result;
    };

    /// <summary>In read-only mode, refuses the tools that change something, without running them.</summary>
    /// <remarks>Also for clients that kept the whole list from an earlier run.</remarks>
    /// <param name="next">Runs the tool.</param>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> RefuseWrites(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => (request, cancellationToken) =>
        request.MatchedPrimitive is McpServerTool { ProtocolTool.Annotations.ReadOnlyHint: not true }
            ? ValueTask.FromResult(ToolErrors.ToResult(ToolErrors.ReadOnlyMode, "", null))
            : next(request, cancellationToken);

    /// <summary>Tells clients that the tool list never changes.</summary>
    /// <remarks>
    /// SDK 2.4.0 always says listChanged: true once there are tools, and has no option for it.
    /// OpenCode would then keep one more request open on each connection, waiting for changes.
    /// </remarks>
    public static McpMessageHandler NeverChanges(McpMessageHandler next) => (context, cancellationToken) =>
    {
        // Only the answers to initialize and server/discover have capabilities.
        if (context.JsonRpcMessage is JsonRpcResponse { Result: JsonObject result }
            && result["capabilities"] is JsonObject capabilities
            && capabilities["tools"] is JsonObject tools)
        {
            tools["listChanged"] = false;
        }

        return next(context, cancellationToken);
    };
}
