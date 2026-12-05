using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

// TOOL-04, layer 2: the server sends the query to the fake plugin, and shapes its answer (SRV-06).
public sealed class EntityToolsTests : IAsyncDisposable
{
    private const int LimitMs = 60_000;
    private const int Total = 600;
    private const int LayerCount = 30;

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly string pipeName = $"amcp-{Guid.NewGuid():N}";
    private readonly NamedPipeServerStream? extraPipe;
    private readonly ConcurrentQueue<Request> received = new();
    private PipeHost? plugin;

    public EntityToolsTests() => extraPipe = PipeHostTests.OpenExtraPipe(pipeName);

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
    public async Task query_entities_sends_every_filter_to_the_conversations_drawing()
    {
        const string Arguments = """{"types":["LINE"],"layers":["Walls"],"block":"Porte","window":{"minX":0,"minY":0,"maxX":10,"maxY":5},"space":"Plan 1","offset":10,"limit":20}""";
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var page = await QueryAsync(server, Arguments, token);

        var request = received.Last();
        Assert.Equal((EntityQuery.Method, "d1"), (request.Method, request.DrawingId));
        Assert.Equal(
            """{"types":["LINE"],"layers":["Walls"],"block":"Porte","window":{"minX":0,"minY":0,"maxX":10,"maxY":5,"crossing":false},"space":"Plan 1","offset":10,"limit":20}""",
            request.Params.GetRawText());
        Assert.Equal((Total, 20, 30), (Int(page, "total"), Int(page, "returned"), Int(page, "nextOffset")));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"handle":"14","type":"LINE","layer":"Layer 00 of the ground floor"}"""), page["rows"]![0]));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Counts_have_the_largest_first_and_say_when_some_are_left_out()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var page = await QueryAsync(server, "{}", token);

        Assert.Equal("""{"offset":0,"limit":50}""", received.Last().Params.GetRawText());
        Assert.Equal(["LINE", "INSERT", "CIRCLE"], page["byType"]!.AsObject().Select(pair => pair.Key));
        Assert.Equal(500, Int(page["byType"]!, "LINE"));
        Assert.Equal(
            [.. Enumerable.Range(LayerCount - EntityTools.MaxCounts, EntityTools.MaxCounts).Reverse().Select(LayerName)],
            page["byLayer"]!.AsObject().Select(pair => pair.Key));
        var returned = Int(page, "returned");
        Assert.Equal(
            $"byLayer has only the 20 largest of 30 layers: filter by layers to count the others. Rows 1 to {returned} of 600. To see more, call again with offset {returned}.",
            page["note"]!.GetValue<string>());
    }

    // 50 rows of about 70 bytes would fit in the 4 KB that a result should have (SRV-06), but not
    // with the counts.
    [Fact(Timeout = LimitMs)]
    public async Task The_rows_fit_in_what_the_counts_leave()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "query_entities", "{}"), token);

        var returned = Int(answer!["structuredContent"]!, "returned");
        Assert.InRange(returned, 30, 49);
        Assert.InRange(Encoding.UTF8.GetByteCount(answer["content"]![0]!["text"]!.GetValue<string>()), 1, Results.MaxTextBytes);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_name_that_isnt_in_the_drawing_gives_the_plugins_error()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "query_entities", """{"layers":["Missing"]}"""), token);

        Assert.True(answer!["isError"]!.GetValue<bool>());
        Assert.Equal("not_found", answer["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.StartsWith("No layer is named Missing.", answer["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{"limit":51}""")]
    [InlineData("""{"offset":-1}""")]
    [InlineData("""{"types":[]}""")]
    [InlineData("""{"window":{"minX":0,"minY":0,"maxX":1}}""")]
    [InlineData("""{"window":{"minX":0,"minY":0,"maxX":1,"maxY":1,"mode":"inside"}}""")]
    [InlineData("""{"layer":"0"}""")]
    public async Task Arguments_that_dont_fit_the_schema_are_refused_before_reaching_AutoCAD(string arguments)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "query_entities", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(received, request => request.Method == EntityQuery.Method);
    }

    private static string LayerName(int i) => $"Layer {i:D2} of the ground floor";

    private static int Int(JsonNode node, string name) => node[name]!.GetValue<int>();

    private static string Call(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    private static async Task<JsonNode> QueryAsync(ServerExchange server, string arguments, CancellationToken token)
    {
        var answer = await server.SendAsync(Call(3, "query_entities", arguments), token);
        Assert.Null(answer!["isError"]);
        return answer["structuredContent"]!;
    }

    // Like the real plugin, with one drawing, d1, and 600 entities: 500 lines, 70 inserts and
    // 30 circles, on 30 layers, from 1 entity on the first to 30 on the last. The rows are lines on
    // the first layer, whose handle is their position plus 10, in hexadecimal.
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

        var query = request.Params.Deserialize(ProtocolJsonContext.Default.EntityQuery)!;
        if (query.Layers?.Contains("Missing") == true)
        {
            return Response.Failure(request.Id, ErrorCode.NotFound, "No layer is named Missing.");
        }

        var list = new EntityList
        {
            Total = Total,
            ByType = new Dictionary<string, int> { ["CIRCLE"] = 30, ["LINE"] = 500, ["INSERT"] = 70 },
            ByLayer = Enumerable.Range(0, LayerCount).ToDictionary(LayerName, i => i + 1),
            Entities =
            [
                .. Enumerable.Range(query.Offset, Math.Clamp(Total - query.Offset, 0, query.Limit))
                    .Select(i => new EntityRow { Handle = (i + 10).ToString("X", System.Globalization.CultureInfo.InvariantCulture), Type = "LINE", Layer = LayerName(0) }),
            ],
        };
        return new Response { Id = request.Id, Result = JsonSerializer.SerializeToElement(list, ProtocolJsonContext.Default.EntityList) };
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
