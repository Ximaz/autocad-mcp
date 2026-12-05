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

    /// <summary>The request did not run.</summary>
    NotReady,

    /// <summary>The request did not run: its drawing isn't open (SRV-12).</summary>
    DrawingClosed,

    /// <summary>
    /// The request may have run, so sending it again could change the drawing twice. Only the
    /// server's end of the pipe uses it: it is never sent.
    /// </summary>
    ConnectionLost,
    Busy,
    Timeout,
    Cancelled,

    /// <summary>Nothing was changed: handlers must check the arguments before their first change.</summary>
    InvalidArguments,

    NotFound,
    UnknownMethod,
    FrameTooLarge,
    HandlerFailed,
}

public sealed class ErrorCodeConverter()
    : JsonStringEnumConverter<ErrorCode>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false);
