using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

// TOOL-04 and TOOL-05, layer 2: the server sends the query to the fake plugin, and shapes its answer (SRV-06).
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

        var page = await ResultAsync(server, "query_entities", Arguments, token);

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

        var page = await ResultAsync(server, "query_entities", "{}", token);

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

    [Fact(Timeout = LimitMs)]
    public async Task get_entities_gives_each_entity_or_its_error_in_the_order_asked()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var page = await ResultAsync(server, "get_entities", """{"handles":["DEAD","1f3"]}""", token);

        var request = received.Last();
        Assert.Equal((EntityDetailsQuery.Method, "d1"), (request.Method, request.DrawingId));
        Assert.Equal("""{"handles":["DEAD","1f3"]}""", request.Params.GetRawText());
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"total":2,"returned":2,"rows":[{"handle":"DEAD","error":"not_found"},{"handle":"1f3","type":"LINE","layer":"Layer 00 of the ground floor","start":[0,0,0],"end":[1.5,2,0]}]}"""),
            page));
    }

    // 50 of these rows would be about 5 KB, more than the 4 KB that a result should have (SRV-06).
    [Fact(Timeout = LimitMs)]
    public async Task get_entities_asks_for_50_handles_at_most_and_gives_what_fits()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);
        var handles = Enumerable.Range(1, 120).Select(i => i.ToString("X", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var list = "[" + string.Join(",", handles.Select(handle => $"\"{handle}\"")) + "]";

        var page = await ResultAsync(server, "get_entities", $$"""{"handles":{{list}}}""", token);

        Assert.Equal(handles[..50], received.Last().Params.Deserialize(ProtocolJsonContext.Default.EntityDetailsQuery)!.Handles);
        var returned = Int(page, "returned");
        Assert.InRange(returned, 1, 49);
        Assert.Equal((120, returned), (Int(page, "total"), Int(page, "nextOffset")));
        Assert.Equal(handles[..returned], page["rows"]!.AsArray().Select(row => row!["handle"]!.GetValue<string>()));

        page = await ResultAsync(server, "get_entities", $$"""{"handles":{{list}},"offset":100}""", token);

        Assert.Equal(handles[100..], received.Last().Params.Deserialize(ProtocolJsonContext.Default.EntityDetailsQuery)!.Handles);
        Assert.Equal((120, 20), (Int(page, "total"), Int(page, "returned")));
        Assert.Null(page["nextOffset"]);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_offset_past_the_last_handle_gives_no_rows_without_asking_AutoCAD()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var page = await ResultAsync(server, "get_entities", """{"handles":["1F3"],"offset":1}""", token);

        Assert.DoesNotContain(received, request => request.Method == EntityDetailsQuery.Method);
        Assert.Equal((1, 0), (Int(page, "total"), Int(page, "returned")));
        Assert.Empty(page["rows"]!.AsArray());
    }

    // The wrong handle is in a later page than the one asked for.
    [Fact(Timeout = LimitMs)]
    public async Task A_wrong_handle_is_refused_with_its_position_in_the_call()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);
        var handles = string.Join(",", Enumerable.Repeat("\"1F3\"", 60)) + ",\"XYZ\"";

        var answer = await server.SendAsync(Call(3, "get_entities", $$"""{"handles":[{{handles}}]}"""), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.StartsWith("handles[60]: \"XYZ\" isn't a handle.", answer["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(received, request => request.Method == EntityDetailsQuery.Method);
    }

    public static TheoryData<string> WrongDetailsArguments =>
    [
        "{}",
        """{"handles":[]}""",
        $$"""{"handles":[{{string.Join(",", Enumerable.Repeat("\"1F3\"", EntityTools.MaxHandles + 1))}}]}""",
        """{"handles":["1F3"],"offset":-1}""",
        """{"handles":["1F3"],"limit":10}""",
    ];

    [Theory(Timeout = LimitMs)]
    [MemberData(nameof(WrongDetailsArguments))]
    public async Task get_entities_refuses_arguments_that_dont_fit_the_schema_before_reaching_AutoCAD(string arguments)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "get_entities", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(received, request => request.Method == EntityDetailsQuery.Method);
    }

    private static string LayerName(int i) => $"Layer {i:D2} of the ground floor";

    private static int Int(JsonNode node, string name) => node[name]!.GetValue<int>();

    private static string Call(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    private static async Task<JsonNode> ResultAsync(ServerExchange server, string tool, string arguments, CancellationToken token)
    {
        var answer = await server.SendAsync(Call(3, tool, arguments), token);
        Assert.Null(answer!["isError"]);
        return answer["structuredContent"]!;
    }

    // Like the real plugin, with one drawing, d1, and 600 entities: 500 lines, 70 inserts and
    // 30 circles, on 30 layers, from 1 entity on the first to 30 on the last. The rows are lines on
    // the first layer, whose handle is their position plus 10, in hexadecimal. get_entities gives
    // the same line for every handle, except DEAD, which isn't in the drawing.
    private static Response Answer(Request request)
    {
        if (request.Method == EntityDetailsQuery.Method)
        {
            var asked = request.Params.Deserialize(ProtocolJsonContext.Default.EntityDetailsQuery)!;
            var details = new EntityDetailsList
            {
                Entities =
                [
                    .. asked.Handles.Select(handle => handle == "DEAD"
                        ? new EntityDetails { Handle = handle, Error = ErrorCode.NotFound }
                        : new EntityDetails { Handle = handle, Type = "LINE", Layer = LayerName(0), Start = [0, 0, 0], End = [1.5, 2, 0] }),
                ],
            };
            return new Response { Id = request.Id, Result = JsonSerializer.SerializeToElement(details, ProtocolJsonContext.Default.EntityDetailsList) };
        }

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
