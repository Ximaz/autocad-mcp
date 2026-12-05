using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

public class MessageTests
{
    // A real number, not JSON text: this would give "1,5" if the culture was used.
    private static readonly JsonElement Json = JsonSerializer.SerializeToElement(new Dictionary<string, double> { ["x"] = 1.5 });

    // The JSON is the same whatever the culture: CI runs these tests in en-US and fr-FR.
    private static readonly Dictionary<string, (Message Message, string Json)> Samples = new()
    {
        ["hello"] = (
            new Hello { ProtocolVersion = 1, ClientName = "server", ClientVersion = "0.1.0" },
            """{"type":"hello","protocolVersion":1,"clientName":"server","clientVersion":"0.1.0"}"""),
        ["hello_ack"] = (
            new HelloAck { ProtocolVersion = 1, PluginVersion = "0.1.0", AutocadVersion = "25.1s", Locale = "FRA", Methods = ["a", "b"] },
            """{"type":"hello_ack","protocolVersion":1,"pluginVersion":"0.1.0","autocadVersion":"25.1s","locale":"FRA","methods":["a","b"]}"""),
        ["hello_ack, refused"] = (
            new HelloAck
            {
                ProtocolVersion = 2,
                PluginVersion = "0.2.0",
                AutocadVersion = "25.1s",
                Locale = "FRA",
                Methods = [],
                Error = new ProtocolError { Code = ErrorCode.VersionMismatch, Message = "Versions 1 and 2" },
            },
            """{"type":"hello_ack","protocolVersion":2,"pluginVersion":"0.2.0","autocadVersion":"25.1s","locale":"FRA","methods":[],"error":{"code":"version_mismatch","message":"Versions 1 and 2"}}"""),
        ["request"] = (
            new Request { Id = long.MaxValue, Method = "a", Params = Json, TimeoutMs = 30000 },
            """{"type":"request","id":9223372036854775807,"method":"a","params":{"x":1.5},"timeoutMs":30000}"""),
        ["response, result"] = (
            new Response { Id = 1, Result = Json },
            """{"type":"response","id":1,"result":{"x":1.5}}"""),
        ["response, error"] = (
            new Response { Id = 1, Error = new ProtocolError { Code = ErrorCode.Busy, Message = "Busy", Details = Json } },
            """{"type":"response","id":1,"error":{"code":"busy","message":"Busy","details":{"x":1.5}}}"""),
        ["cancel"] = (
            new Cancel { Id = 1 },
            """{"type":"cancel","id":1}"""),
        ["progress"] = (
            new ProgressMessage { Id = 1, Progress = new Progress { Done = 1000, Total = 100000 } },
            """{"type":"progress","id":1,"progress":{"done":1000,"total":100000}}"""),
        ["progress, message"] = (
            new ProgressMessage { Id = 1, Progress = new Progress { Done = 1, Total = 2, Message = "Lines" } },
            """{"type":"progress","id":1,"progress":{"done":1,"total":2,"message":"Lines"}}"""),
    };

    public static TheoryData<string> SampleNames() => [.. Samples.Keys];

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void Writes_the_exact_json(string name) =>
        Assert.Equal(Samples[name].Json, Encoding.UTF8.GetString(Samples[name].Message.ToJson()));

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void Reads_back_what_it_writes(string name)
    {
        var (message, json) = Samples[name];

        var read = Read(json);

        Assert.IsType(message.GetType(), read);
        Assert.Equal(json, Encoding.UTF8.GetString(read.ToJson()));
    }

    [Fact]
    public void Every_message_type_has_a_sample()
    {
        var types = typeof(Message).GetCustomAttributes<JsonDerivedTypeAttribute>().Select(a => a.DerivedType);

        Assert.Equal(types.ToHashSet(), Samples.Values.Select(s => s.Message.GetType()).ToHashSet());
    }

    [Fact]
    public void Error_codes_are_the_agreed_names()
    {
        string[] names =
        [
            "version_mismatch", "not_ready", "drawing_closed", "connection_lost", "busy", "timeout", "cancelled",
            "invalid_arguments", "not_found", "unknown_method", "frame_too_large", "handler_failed",
        ];

        foreach (var (code, name) in Enum.GetValues<ErrorCode>().Zip(names))
        {
            var json = $$$"""{"type":"response","id":1,"error":{"code":"{{{name}}}","message":""}}""";
            Assert.Equal(code, Assert.IsType<Response>(Read(json)).Error?.Code);
            Assert.Equal(json, Encoding.UTF8.GetString(Read(json).ToJson()));
        }

        Assert.Equal(names.Length, Enum.GetValues<ErrorCode>().Length);
    }

    // A newer version can add properties to the handshake and still be understood.
    [Fact]
    public void Ignores_unknown_properties() =>
        Assert.IsType<Hello>(Read("""{"type":"hello","protocolVersion":2,"clientName":"a","clientVersion":"b","new":{}}"""));

    [Fact]
    public void Unknown_type_is_named_in_the_error() =>
        Assert.Contains("'nope'", Assert.Throws<JsonException>(() => Read("""{"type":"nope","id":1}""")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"type":"cancel","id":1""")]
    [InlineData("""{"type":"cancel","id":1} {}""")]
    [InlineData("""{"type":null,"id":1}""")]
    [InlineData("""{"type":1,"id":1}""")]
    [InlineData("""{"type":"Cancel","id":1}""")]
    [InlineData("""{"id":1}""")]
    [InlineData("""{"id":1,"type":"cancel"}""")]
    [InlineData("""{"type":"cancel"}""")]
    [InlineData("""{"type":"cancel","id":null}""")]
    [InlineData("""{"type":"cancel","id":"1"}""")]
    [InlineData("""{"type":"cancel","id":1.5}""")]
    [InlineData("""{"type":"cancel","id":9223372036854775808}""")]
    [InlineData("""{"type":"hello","protocolVersion":1,"clientName":null,"clientVersion":""}""")]
    [InlineData("""{"type":"hello","protocolVersion":1,"clientName":"","clientVersion":null}""")]
    [InlineData("""{"type":"hello_ack","protocolVersion":1,"pluginVersion":null,"autocadVersion":"","locale":"","methods":[]}""")]
    [InlineData("""{"type":"hello_ack","protocolVersion":1,"pluginVersion":"","autocadVersion":null,"locale":"","methods":[]}""")]
    [InlineData("""{"type":"hello_ack","protocolVersion":1,"pluginVersion":"","autocadVersion":"","locale":null,"methods":[]}""")]
    [InlineData("""{"type":"hello_ack","protocolVersion":1,"pluginVersion":"","autocadVersion":"","locale":"","methods":null}""")]
    [InlineData("""{"type":"request","id":1,"method":null,"params":{},"timeoutMs":1}""")]
    [InlineData("""{"type":"request","id":1,"method":"a","timeoutMs":1}""")]
    [InlineData("""{"type":"response","id":1,"error":{"code":"busy","message":null}}""")]
    [InlineData("""{"type":"response","id":1,"error":{"code":"nope","message":""}}""")]
    [InlineData("""{"type":"response","id":1,"error":{"code":2,"message":""}}""")]
    [InlineData("""{"type":"progress","id":1,"progress":null}""")]
    public void Invalid_messages_are_rejected(string json) => Assert.Throws<JsonException>(() => Read(json));

    [Fact]
    public void Nesting_is_limited_to_64_levels()
    {
        // The message itself is level 1, so "params" can have 63.
        Assert.IsType<Request>(Read(Nested(63)));
        Assert.Throws<JsonException>(() => Read(Nested(64)));

        static string Nested(int levels) =>
            $$"""{"type":"request","id":1,"method":"a","params":{{string.Concat(Enumerable.Repeat("""{"a":""", levels))}}1{{new string('}', levels)}},"timeoutMs":1}""";
    }

    private static Message Read(string json) => Message.FromJson(Encoding.UTF8.GetBytes(json));
}
