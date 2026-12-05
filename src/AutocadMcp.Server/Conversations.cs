using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>
/// The drawing of each conversation (SRV-12), so that the AI never works in a drawing the user
/// didn't name. Only in memory: after a restart, each conversation chooses its drawing again.
/// </summary>
internal sealed class Conversations
{
    /// <summary>OpenCode's conversation ID, in the _meta of each tools/call.</summary>
    public const string SessionKey = "ai.opencode/sessionID";

    private readonly ConcurrentDictionary<string, ChosenDrawing> drawings = new(StringComparer.Ordinal);

    /// <returns>Null if the conversation has none yet.</returns>
    public ChosenDrawing? DrawingOf(RequestContext<CallToolRequestParams> call) => drawings.GetValueOrDefault(Key(call));

    public void Use(RequestContext<CallToolRequestParams> call, ChosenDrawing drawing) => drawings[Key(call)] = drawing;

    // Without OpenCode's ID, the whole server is one conversation.
    private static string Key(RequestContext<CallToolRequestParams> call) =>
        call.Params?.Meta?[SessionKey] is JsonValue value && value.TryGetValue<string>(out var id) ? id : "";
}

/// <param name="Id">The plugin's ID for it.</param>
/// <param name="Name">Its full path, or its name if it was never saved, when it was chosen.</param>
internal sealed record ChosenDrawing(string Id, string Name);
