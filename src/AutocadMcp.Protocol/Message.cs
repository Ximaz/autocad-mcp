using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutocadMcp.Protocol;

/// <summary>A message on the pipe. In JSON, "type" says which one it is and always comes first.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(HelloAck), "hello_ack")]
[JsonDerivedType(typeof(Request), "request")]
[JsonDerivedType(typeof(Response), "response")]
[JsonDerivedType(typeof(Cancel), "cancel")]
[JsonDerivedType(typeof(ProgressMessage), "progress")]
public abstract record Message
{
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, ProtocolJsonContext.Default.Message);

    /// <exception cref="JsonException">The message is invalid, whatever the reason.</exception>
    public static Message FromJson(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            return JsonSerializer.Deserialize(utf8Json, ProtocolJsonContext.Default.Message)
                ?? throw new JsonException("The message is null.");
        }
        catch (NotSupportedException e)
        {
            // .NET's error when "type" is missing or isn't first.
            throw new JsonException("The message must start with its \"type\".", e);
        }
    }

    // .NET 8 checks that required properties are present, but accepts null for them.
    private protected static void RequireNotNull(
        object? value, [CallerArgumentExpression(nameof(value))] string? name = null)
    {
        if (value is null)
        {
            throw new JsonException($"{name} must not be null.");
        }
    }
}

// Never rename, remove or add a required property in Hello, HelloAck and ProtocolError,
// and never rename "version_mismatch": two different versions must still understand
// each other to report the mismatch.

/// <summary>The first message on a connection, from the server to the plugin.</summary>
public sealed record Hello : Message, IJsonOnDeserialized
{
    public required int ProtocolVersion { get; init; }
    public required string ClientName { get; init; }
    public required string ClientVersion { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        RequireNotNull(ClientName);
        RequireNotNull(ClientVersion);
    }
}

/// <summary>The plugin's answer to <see cref="Hello"/>. With an error, the connection is refused.</summary>
public sealed record HelloAck : Message, IJsonOnDeserialized
{
    public required int ProtocolVersion { get; init; }
    public required string PluginVersion { get; init; }

    /// <summary>AutoCAD's ACADVER variable.</summary>
    public required string AutocadVersion { get; init; }

    /// <summary>AutoCAD's LOCALE variable.</summary>
    public required string Locale { get; init; }

    /// <summary>The methods this plugin can run.</summary>
    public required IReadOnlyList<string> Methods { get; init; }

    public ProtocolError? Error { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        RequireNotNull(PluginVersion);
        RequireNotNull(AutocadVersion);
        RequireNotNull(Locale);
        RequireNotNull(Methods);
    }
}

/// <summary>Asks the plugin to run a method.</summary>
public sealed record Request : Message, IJsonOnDeserialized
{
    /// <summary>Chosen by the client, unique per connection.</summary>
    public required long Id { get; init; }

    public required string Method { get; init; }

    /// <summary>A JSON object, checked by the method's handler.</summary>
    public required JsonElement Params { get; init; }

    /// <summary>
    /// The ID of the drawing to run in, from <see cref="DrawingList"/> (SRV-12). Only methods
    /// that use no drawing, like <see cref="DrawingList.Method"/>, run without it.
    /// </summary>
    public string? DrawingId { get; init; }

    /// <summary>The plugin abandons the work after this time.</summary>
    public required int TimeoutMs { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => RequireNotNull(Method);
}

/// <summary>The outcome of a request: an error, or a result.</summary>
public sealed record Response : Message
{
    public required long Id { get; init; }
    public JsonElement? Result { get; init; }
    public ProtocolError? Error { get; init; }

    /// <summary>
    /// The drawing that the request used: its full path, or its name if it was never saved. Null
    /// if the request ended before choosing one, or if the plugin is older. For the audit log (SRV-08).
    /// </summary>
    public string? Drawing { get; init; }

    public static Response Failure(long id, ErrorCode code, string message) =>
        new() { Id = id, Error = new ProtocolError { Code = code, Message = message } };
}

/// <summary>Asks the plugin to stop a request.</summary>
public sealed record Cancel : Message
{
    public required long Id { get; init; }
}

/// <summary>Says how far a request has got.</summary>
public sealed record ProgressMessage : Message, IJsonOnDeserialized
{
    public required long Id { get; init; }
    public required Progress Progress { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => RequireNotNull(Progress);
}

public sealed record Progress
{
    public required int Done { get; init; }
    public required int Total { get; init; }
    public string? Message { get; init; }
}
