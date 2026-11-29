using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutocadMcp.Protocol;

public sealed record ProtocolError : IJsonOnDeserialized
{
    public required ErrorCode Code { get; init; }
    public required string Message { get; init; }
    public JsonElement? Details { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Message is null)
        {
            throw new JsonException("Message must not be null.");
        }
    }
}

/// <summary>Written in snake_case in JSON, like "version_mismatch".</summary>
[JsonConverter(typeof(ErrorCodeConverter))]
public enum ErrorCode
{
    VersionMismatch,
    NotReady,
    Busy,
    Timeout,
    Cancelled,
    InvalidArguments,
    NotFound,
    UnknownMethod,
    FrameTooLarge,
    HandlerFailed,
}

internal sealed class ErrorCodeConverter()
    : JsonStringEnumConverter<ErrorCode>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false);
