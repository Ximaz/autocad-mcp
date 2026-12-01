using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AutocadMcp.Protocol;

namespace AutocadMcp.Server;

/// <summary>
/// A failure to explain to the model. Tools throw it, and <see cref="ToolErrors"/> turns it
/// into their result.
/// </summary>
/// <param name="code">One of the codes in <see cref="ToolErrors"/>.</param>
/// <param name="message">
/// What went wrong, with everything the model needs, like the invalid fields. It doesn't get
/// <paramref name="details"/>.
/// </param>
/// <param name="details">Only for programs.</param>
[SuppressMessage("Design", "CA1032", Justification = "It must always have an error code.")]
internal sealed class ToolException(string code, string message, JsonElement? details = null) : Exception(message)
{
    /// <summary>The plugin's error, or the one from the connection to it.</summary>
    public ToolException(ProtocolError error)
        : this(ToolErrors.NameOf(error.Code), error.Message, error.Details)
    {
    }

    public string Code { get; } = code;

    public JsonElement? Details { get; } = details;
}
