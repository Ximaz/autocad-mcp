using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

// TOOL-02, layer 2: the server asks the fake plugin for a page and shapes it (SRV-06).
public sealed class LayerToolsTests : IAsyncDisposable
{
    private const int LimitMs = 60_000;
    private const int Total = 120;

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly string pipeName = $"amcp-{Guid.NewGuid():N}";
    private readonly NamedPipeServerStream? extraPipe;
    private readonly ConcurrentQueue<Request> received = new();
    private PipeHost? plugin;

    public LayerToolsTests() => extraPipe = PipeHostTests.OpenExtraPipe(pipeName);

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

        TestFolder.Delete(folder);
    }

    [Fact(Timeout = LimitMs)]
    public async Task list_layers_asks_for_its_page_in_the_conversations_drawing_and_says_how_to_get_the_next()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var page = await ListAsync(server, 3, """{"offset":10,"limit":20,"withCounts":true}""", token);

        var request = received.Last();
        Assert.Equal((LayerList.Method, "d1"), (request.Method, request.DrawingId));
        Assert.Equal("""{"offset":10,"limit":20,"withCounts":true}""", request.Params.GetRawText());
        Assert.Equal((Total, 20, 30), (Int(page, "total"), Int(page, "returned"), Int(page, "nextOffset")));
        Assert.Equal("Rows 11 to 30 of 120. To see more, call again with offset 30.", page["note"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"name":"L10","on":true,"frozen":false,"locked":false,"color":"red","linetype":"Continuous","lineweight":0.25,"plottable":true,"current":false,"entities":10}"""),
            page["rows"]![0]));
    }

    // About 150 bytes a layer: a page has as many as fit in the 4 KB that a result should have (SRV-06).
    [Fact(Timeout = LimitMs)]
    public async Task By_default_a_page_has_as_many_layers_as_fit_and_the_last_page_has_no_next()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var first = await ListAsync(server, 3, "{}", token);
        var last = await ListAsync(server, 4, """{"offset":110}""", token);

        Assert.Equal("""{"offset":0,"limit":50,"withCounts":false}""", received.ElementAt(1).Params.GetRawText());
        var returned = Int(first, "returned");
        Assert.InRange(returned, 20, 49);
        Assert.Equal(returned, Int(first, "nextOffset"));
        Assert.InRange(Encoding.UTF8.GetByteCount(first.ToJsonString()), 1, Results.MaxTextBytes);
        Assert.Null(first["rows"]![0]!["entities"]);
        Assert.Equal(10, Int(last, "returned"));
        Assert.Null(last["nextOffset"]);
        Assert.Null(last["note"]);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{"limit":51}""")]
    [InlineData("""{"limit":0}""")]
    [InlineData("""{"offset":-1}""")]
    public async Task Arguments_out_of_range_are_refused_before_reaching_AutoCAD(string arguments)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "list_layers", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(received, request => request.Method == LayerList.Method);
    }

    private static int Int(JsonNode page, string name) => page[name]!.GetValue<int>();

    private static string Call(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    private static async Task<JsonNode> ListAsync(ServerExchange server, int id, string arguments, CancellationToken token)
    {
        var answer = await server.SendAsync(Call(id, "list_layers", arguments), token);
        Assert.Null(answer!["isError"]);
        return answer["structuredContent"]!;
    }

    // Like the real plugin, with one drawing, d1, and 120 layers: L0 to L119.
    private static Response Answer(Request request)
    {
        if (request.Method == DrawingList.Method)
        {
            return new Response
            {
                Id = request.Id,
                Result = JsonSerializer.SerializeToElement(
                    new DrawingList { Drawings = [new ListedDrawing { Id = "d1", Name = "A.dwg", Active = true }] },
                    ProtocolJsonContext.Default.DrawingList),
            };
        }

        var parameters = request.Params.Deserialize(ProtocolJsonContext.Default.LayerListParams)!;
        var list = new LayerList
        {
            Total = Total,
            Layers =
            [
                .. Enumerable.Range(parameters.Offset, Math.Clamp(Total - parameters.Offset, 0, parameters.Limit)).Select(i => new LayerInfo
                {
                    Name = $"L{i}",
                    On = true,
                    Frozen = false,
                    Locked = false,
                    Color = "red",
                    Linetype = "Continuous",
                    Lineweight = 0.25,
                    Plottable = true,
                    Current = i == 0,
                    Entities = parameters.WithCounts ? i : null,
                }),
            ],
        };
        return new Response { Id = request.Id, Result = JsonSerializer.SerializeToElement(list, ProtocolJsonContext.Default.LayerList) };
    }

    private async Task<ServerExchange> StartAsync(CancellationToken token)
    {
        plugin = new PipeHost(
            pipeName,
            PipeHostTests.Ack,
            (request, _, _) =>
            {
                received.Enqueue(request);
                return Task.FromResult(Answer(request));
            },
            _ => { });
        plugin.Start();
        var server = new ServerExchange(folder, _ => { }, () => pipeName);
        await server.SendAsync(ServerExchange.Initialize, token);
        await server.SendAsync(ServerExchange.Initialized, token);
        await server.SendAsync(Call(2, "use_drawing", """{"drawing":"selected"}"""), token);
        return server;
    }
}
