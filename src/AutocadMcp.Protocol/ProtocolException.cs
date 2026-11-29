using System.Diagnostics.CodeAnalysis;

namespace AutocadMcp.Protocol;

[SuppressMessage("Design", "CA1032", Justification = "It must always have an error code.")]
public sealed class ProtocolException(ErrorCode code, string message) : Exception(message)
{
    public ErrorCode Code { get; } = code;
}
