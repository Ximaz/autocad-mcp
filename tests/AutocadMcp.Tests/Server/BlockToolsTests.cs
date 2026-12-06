using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

// TOOL-09, layer 2: the server sends the calls to the fake plugin, and shapes its answers (SRV-06).
public sealed class BlockToolsTests : IAsyncDisposable
{
    private const int LimitMs = 60_000;
    private const int Total = 70;

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly string pipeName = $"amcp-{Guid.NewGuid():N}";
    private readonly NamedPipeServerStream? extraPipe;
    private readonly ConcurrentQueue<Request> received = new();
    private PipeHost? plugin;

    public BlockToolsTests() => extraPipe = PipeHostTests.OpenExtraPipe(pipeName);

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
    public async Task list_blocks_asks_for_its_page_in_the_conversations_drawing_and_says_how_to_get_the_next()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var page = await ListAsync(server, 3, """{"offset":10,"limit":20,"includeAnonymous":false,"withReferenceCounts":true}""", token);

        var request = received.Last();
        Assert.Equal((BlockListParams.Method, "d1"), (request.Method, request.DrawingId));
        Assert.Equal("""{"offset":10,"limit":20,"includeAnonymous":false,"withReferenceCounts":true}""", request.Params.GetRawText());
        Assert.Equal((Total, 20, 30), (Int(page, "total"), Int(page, "returned"), Int(page, "nextOffset")));
        Assert.Equal("Rows 11 to 30 of 70. To see more, call again with offset 30.", page["note"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"name":"B10","entities":10,"basePoint":[0,0,0],"attributes":[{"tag":"REF","prompt":"Reference","default":"B10-1"}],"references":10}"""),
            page["rows"]![0]));
    }

    // About 120 bytes a block: a page has as many as fit in the 4 KB that a result should have (SRV-06).
    [Fact(Timeout = LimitMs)]
    public async Task By_default_a_page_has_as_many_blocks_as_fit_and_the_last_page_has_no_next()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var first = await ListAsync(server, 3, "{}", token);
        var last = await ListAsync(server, 4, """{"offset":60}""", token);

        Assert.Equal("""{"offset":0,"limit":50,"includeAnonymous":false,"withReferenceCounts":false}""", received.ElementAt(1).Params.GetRawText());
        var returned = Int(first, "returned");
        Assert.InRange(returned, 20, 49);
        Assert.Equal(returned, Int(first, "nextOffset"));
        Assert.InRange(Encoding.UTF8.GetByteCount(first.ToJsonString()), 1, Results.MaxTextBytes);
        Assert.Null(first["rows"]![0]!["references"]);
        Assert.Equal(10, Int(last, "returned"));
        Assert.Null(last["nextOffset"]);
        Assert.Null(last["note"]);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{"limit":51}""")]
    [InlineData("""{"limit":0}""")]
    [InlineData("""{"offset":-1}""")]
    [InlineData("""{"includeLayouts":true}""")]
    public async Task Arguments_that_dont_fit_the_schema_are_refused_before_reaching_AutoCAD(string arguments)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "list_blocks", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(received, request => request.Method == BlockListParams.Method);
    }

    private static int Int(JsonNode page, string name) => page[name]!.GetValue<int>();

    private static string Call(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    private static async Task<JsonNode> ListAsync(ServerExchange server, int id, string arguments, CancellationToken token)
    {
        var answer = await server.SendAsync(Call(id, "list_blocks", arguments), token);
        Assert.Null(answer!["isError"]);
        return answer["structuredContent"]!;
    }

    // Like the real plugin, with one drawing, d1, and 70 blocks: B0 to B69, each with one attribute.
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

        var parameters = request.Params.Deserialize(ProtocolJsonContext.Default.BlockListParams)!;
        var list = new BlockList
        {
            Total = Total,
            Blocks =
            [
                .. Enumerable.Range(parameters.Offset, Math.Clamp(Total - parameters.Offset, 0, parameters.Limit)).Select(i => new BlockInfo
                {
                    Name = $"B{i}",
                    Entities = i,
                    BasePoint = [0, 0, 0],
                    Attributes = [new BlockAttributeInfo { Tag = "REF", Prompt = "Reference", Default = $"B{i}-1" }],
                    References = parameters.WithReferenceCounts ? i : null,
                }),
            ],
        };
        return new Response { Id = request.Id, Result = JsonSerializer.SerializeToElement(list, ProtocolJsonContext.Default.BlockList) };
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
