using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

public sealed class DrawingToolsTests : IAsyncDisposable
{
    private const int LimitMs = 60_000;
    private const string Call = """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_drawing_info","arguments":{}}}""";
    private const string List = """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""";

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly string pipeName = $"amcp-{Guid.NewGuid():N}";
    private readonly NamedPipeServerStream? extraPipe;
    private PipeHost? plugin;

    public DrawingToolsTests() => extraPipe = PipeHostTests.OpenExtraPipe(pipeName);

    public async ValueTask DisposeAsync()
    {
        if (plugin is not null)
        {
            await plugin.DisposeAsync();
        }

        if (extraPipe is not null)
        {
            await extraPipe.DisposeAsync();
        }

        Directory.Delete(folder, recursive: true);
    }

    [Theory(Timeout = LimitMs)]
    [MemberData(nameof(DrawingInfoTests.SampleNames), MemberType = typeof(DrawingInfoTests))]
    public async Task get_drawing_info_gives_the_plugins_summary_as_it_is(string sample)
    {
        var token = TestContext.Current.CancellationToken;
        var (info, json) = DrawingInfoTests.Samples[sample];
        Request? received = null;
        plugin = new PipeHost(
            pipeName,
            PipeHostTests.Ack,
            (request, _, _) =>
            {
                received = request;
                var result = JsonSerializer.SerializeToElement(info, ProtocolJsonContext.Default.DrawingInfo);
                return Task.FromResult(new Response { Id = request.Id, Result = result });
            },
            _ => { });
        plugin.Start();
        await using var server = new ServerExchange(folder, _ => { }, () => pipeName);
        await server.SendAsync(ServerExchange.Initialize, token);
        await server.SendAsync(ServerExchange.Initialized, token);

        var answer = (await server.SendAsync(Call, token))!;
        var tools = (await server.SendAsync(List, token))!;

        Assert.Equal(DrawingInfo.Method, received?.Method);
        Assert.Equal("{}", received?.Params.GetRawText());
        Assert.Equal(120_000, received?.TimeoutMs);

        // The same JSON in both, with "." in numbers whatever the culture.
        Assert.Null(answer["isError"]);
        var text = answer["content"]![0]!["text"]!.GetValue<string>();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), answer["structuredContent"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(text)));

        // The pipe's JSON has \u00E7 for "ç", but the model reads the letter itself.
        Assert.DoesNotContain(@"\u", text, StringComparison.Ordinal);

        var schema = tools["tools"]!.AsArray().Single(tool => tool!["name"]!.GetValue<string>() == "get_drawing_info")!["outputSchema"]!;
        Assert.Null(Arguments.Check(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json),
            JsonElement.Parse(schema.ToJsonString())));
    }
}
