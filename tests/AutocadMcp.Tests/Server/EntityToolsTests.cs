using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

// TOOL-04 to TOOL-08, layer 2: the server sends the query to the fake plugin, and shapes its answer (SRV-06).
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
    [InlineData("""{"types":[null]}""")]
    [InlineData("""{"layers":["0",null]}""")]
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

    // 1,500 items: two requests of the batch runner (SRV-05).
    [Fact(Timeout = LimitMs)]
    public async Task create_entities_sends_the_items_in_chunks_to_the_conversations_drawing_and_sums_up()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "create_entities", $$"""{"items":[{{Lines(1500, missingAt: 1200)}}],"space":"Plan 1","createMissingLayers":true}"""), token);

        var requests = received.Where(request => request.Method == EntityCreation.Method).ToList();
        Assert.Equal([1000, 500], requests.Select(request => request.Params.GetProperty("items").GetArrayLength()));
        Assert.All(requests, request => Assert.Equal("d1", request.DrawingId));
        Assert.All(requests, request => Assert.Equal("Plan 1", request.Params.GetProperty("space").GetString()));
        Assert.All(requests, request => Assert.True(request.Params.GetProperty("createMissingLayers").GetBoolean()));
        Assert.Equal(
            """{"type":"LINE","start":[0,1],"end":[10,1]}""",
            requests[0].Params.GetProperty("items")[1].GetRawText());
        var summary = answer!["structuredContent"]!;
        Assert.Equal((1500, 1499, 1, 0), (Int(summary, "total"), Int(summary, "ok"), Int(summary, "failed"), Int(summary, "skipped")));
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""[{"index":1200,"code":"not_found","message":"No layer is named Missing."}]"""),
            summary["failedItems"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"index":1,"handle":"3E9"}"""), summary["created"]![1]));
        Assert.Contains("find the others with query_entities", summary["note"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{"type":"CIRCLE","center":[0,0],"radius":-1}""", "items[1]: radius must be more than 0.")]
    [InlineData("""{"type":"TEXT","content":"","position":[0,0]}""", "items[1]: content can't be empty.")]
    [InlineData("""{"type":"LINE","start":[0,0]}""", "items[1]: LINE needs start, end.")]
    [InlineData("""{"type":"LINE","start":[0,0],"end":[1,1],"radius":1}""", "items[1]: LINE has no radius.")]
    public async Task An_invalid_item_refuses_the_whole_call_before_reaching_AutoCAD(string item, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "create_entities", $$"""{"items":[{{Lines(1)}},{{item}}]}"""), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.StartsWith(expected, answer["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(received, request => request.Method == EntityCreation.Method);
    }

    // The wrong item is in the second chunk: the first one isn't created either.
    [Fact(Timeout = LimitMs)]
    public async Task A_wrong_item_after_the_first_chunk_is_named_by_its_position_in_the_call()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "create_entities", $$"""{"items":[{{Lines(1001)}},{"type":"LINE","start":[0]}]}"""), token);

        Assert.StartsWith("items[1001]: LINE needs start, end.", answer!["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(received, request => request.Method == EntityCreation.Method);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[{"type":"SPLINE"}]}""")]
    [InlineData("""{"items":[{"type":"line","start":[0,0],"end":[1,1]}]}""")]
    [InlineData("""{"items":[{"start":[0,0],"end":[1,1]}]}""")]
    [InlineData("""{"items":[{"type":"LINE","start":[0,0],"end":[1,1],"width":1}]}""")]
    [InlineData("""{"items":[{"type":"LINE","start":[0,0],"end":[1,1]}],"layer":"0"}""")]
    public async Task create_entities_refuses_arguments_that_dont_fit_the_schema_before_reaching_AutoCAD(string arguments)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "create_entities", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(received, request => request.Method == EntityCreation.Method);
    }

    [Fact(Timeout = LimitMs)]
    public async Task modify_entities_sends_the_items_in_chunks_to_the_conversations_drawing_and_sums_up()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);
        var items = string.Join(",", Enumerable.Range(0, 1500).Select(i => $$"""{"handle":"{{(i == 1200 ? "DEAD" : (i + 10).ToString("X", System.Globalization.CultureInfo.InvariantCulture))}}","move":[1,0]}"""));

        var answer = await server.SendAsync(Call(3, "modify_entities", $$"""{"items":[{{items}}]}"""), token);

        var requests = received.Where(request => request.Method == EntityChanges.Method).ToList();
        Assert.Equal([1000, 500], requests.Select(request => request.Params.GetProperty("items").GetArrayLength()));
        Assert.All(requests, request => Assert.Equal("d1", request.DrawingId));
        Assert.Equal("""{"handle":"B","move":[1,0]}""", requests[0].Params.GetProperty("items")[1].GetRawText());
        var summary = answer!["structuredContent"]!;
        Assert.Equal((1500, 1499, 1, 0), (Int(summary, "total"), Int(summary, "ok"), Int(summary, "failed"), Int(summary, "skipped")));
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""[{"index":1200,"code":"not_found","message":"No entity has the handle DEAD, or it was erased."}]"""),
            summary["failedItems"]));
        Assert.Empty(summary["created"]!.AsArray());
        Assert.Null(summary["note"]);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{"handle":"2CE"}""", "items[1]: Nothing to change:")]
    [InlineData("""{"handle":"2CX","layer":"0"}""", "items[1]: \"2CX\" isn't a handle.")]
    [InlineData("""{"handle":"2CE","move":[1,0],"rotate":{"center":[0,0],"angle":90}}""", "items[1]: Give move, rotate and scale in separate items")]
    [InlineData("""{"handle":"2CE","scale":{"center":[0,0],"factor":0}}""", "items[1]: scale.factor must be more than 0.")]
    public async Task An_invalid_change_refuses_the_whole_call_before_reaching_AutoCAD(string item, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "modify_entities", $$"""{"items":[{"handle":"A","layer":"0"},{{item}}]}"""), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.StartsWith(expected, answer["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(received, request => request.Method == EntityChanges.Method);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[{"layer":"0"}]}""")]
    [InlineData("""{"items":[{"handle":"2CE","width":1}]}""")]
    [InlineData("""{"items":[{"handle":"2CE","rotate":{"center":[0,0]}}]}""")]
    [InlineData("""{"items":[{"handle":"2CE","lineweight":0.25}]}""")]
    [InlineData("""{"items":[{"handle":"2CE","attributes":[]}]}""")]
    public async Task modify_entities_refuses_arguments_that_dont_fit_the_schema_before_reaching_AutoCAD(string arguments)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "modify_entities", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(received, request => request.Method == EntityChanges.Method);
    }

    [Fact(Timeout = LimitMs)]
    public async Task delete_entities_sends_the_handles_in_chunks_to_the_conversations_drawing_and_sums_up()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);
        var handles = string.Join(",", Enumerable.Range(0, 1500).Select(i => $"\"{(i == 1200 ? "DEAD" : Hex(i + 10))}\""));

        var answer = await server.SendAsync(Call(3, "delete_entities", $$"""{"handles":[{{handles}}]}"""), token);

        var requests = received.Where(request => request.Method == EntityDeletion.Method).ToList();
        Assert.Equal([1000, 500], requests.Select(request => request.Params.GetProperty("handles").GetArrayLength()));
        Assert.All(requests, request => Assert.Equal("d1", request.DrawingId));
        Assert.DoesNotContain(received, request => request.Method == EntityMatch.Method);
        var summary = answer!["structuredContent"]!;
        Assert.Equal((1500, 1499, 1, 0), (Int(summary, "total"), Int(summary, "ok"), Int(summary, "failed"), Int(summary, "skipped")));
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""[{"index":1200,"code":"not_found","message":"No entity has the handle DEAD, or it was erased."}]"""),
            summary["failedItems"]));
    }

    // The fake plugin's filters match its 600 entities.
    [Fact(Timeout = LimitMs)]
    public async Task With_filters_delete_entities_deletes_what_they_match_if_it_is_the_expected_count()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var summary = await ResultAsync(
            server,
            "delete_entities",
            """{"types":["LINE"],"layers":["TEMP"],"block":"Porte","window":{"minX":0,"minY":0,"maxX":10,"maxY":5},"space":"Plan 1","expectedCount":600}""",
            token);

        var match = Assert.Single(received, request => request.Method == EntityMatch.Method);
        Assert.Equal("d1", match.DrawingId);
        Assert.Equal(
            """{"types":["LINE"],"layers":["TEMP"],"block":"Porte","window":{"minX":0,"minY":0,"maxX":10,"maxY":5,"crossing":false},"space":"Plan 1","expectedCount":600}""",
            match.Params.GetRawText());
        var deletion = Assert.Single(received, request => request.Method == EntityDeletion.Method);
        Assert.Equal(
            Enumerable.Range(10, 600).Select(Hex),
            deletion.Params.GetProperty("handles").EnumerateArray().Select(handle => handle.GetString()));
        Assert.Equal((600, 600, 0), (Int(summary, "total"), Int(summary, "ok"), Int(summary, "failed")));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_wrong_count_deletes_nothing_and_never_gives_the_real_one()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "delete_entities", """{"layers":["TEMP"],"expectedCount":12}"""), token);

        Assert.Equal("invalid_arguments", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.StartsWith("The filters don't match exactly 12 entities, so nothing was deleted.", answer["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(answer["structuredContent"]);
        Assert.DoesNotContain("600", answer.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(received, request => request.Method == EntityDeletion.Method);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{}""", "Give handles, or filters with expectedCount: how many entities query_entities found with them.")]
    [InlineData("""{"layers":["TEMP"]}""", "Give handles, or filters with expectedCount: how many")]
    [InlineData("""{"handles":["2CE"],"expectedCount":1}""", "Give handles, or filters with expectedCount, not both.")]
    [InlineData("""{"handles":["2CE"],"space":"Plan 1"}""", "Give handles, or filters with expectedCount, not both.")]
    [InlineData("""{"handles":["2CE","XYZ"]}""", "handles[1]: \"XYZ\" isn't a handle.")]
    public async Task delete_entities_needs_handles_or_filters_with_a_count_and_refuses_the_rest_before_reaching_AutoCAD(string arguments, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "delete_entities", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.StartsWith(expected, answer["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(received, request => request.Method is EntityMatch.Method or EntityDeletion.Method);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{"handles":[]}""")]
    [InlineData("""{"types":[],"expectedCount":1}""")]
    [InlineData("""{"types":[null],"expectedCount":1}""")]
    [InlineData("""{"layers":[null],"expectedCount":1}""")]
    [InlineData("""{"handles":[null]}""")]
    [InlineData("""{"expectedCount":0}""")]
    [InlineData("""{"expectedCount":100001}""")]
    [InlineData("""{"handles":["2CE"],"limit":1}""")]
    public async Task delete_entities_refuses_arguments_that_dont_fit_the_schema_before_reaching_AutoCAD(string arguments)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "delete_entities", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(received, request => request.Method is EntityMatch.Method or EntityDeletion.Method);
    }

    private static string Hex(int value) => value.ToString("X", System.Globalization.CultureInfo.InvariantCulture);

    // Lines from [0, i] to [10, i]. The one at missingAt is on the layer Missing.
    private static string Lines(int count, int missingAt = -1) => string.Join(
        ",",
        Enumerable.Range(0, count).Select(i => i == missingAt
            ? $$"""{"type":"LINE","layer":"Missing","start":[0,{{i}}],"end":[10,{{i}}]}"""
            : $$"""{"type":"LINE","start":[0,{{i}}],"end":[10,{{i}}]}"""));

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
    // the same line for every handle, except DEAD, which isn't in the drawing. create_entities
    // creates every item, except those on the layer Missing, with the handle 1000 + its index.
    // modify_entities changes every entity, except DEAD, and delete_entities deletes them. The
    // filters of match_entities match the 600 entities.
    private static Response Answer(Request request)
    {
        if (request.Method == EntityMatch.Method)
        {
            var match = request.Params.Deserialize(ProtocolJsonContext.Default.EntityMatch)!;
            return match.ExpectedCount != Total
                ? Response.Failure(request.Id, ErrorCode.InvalidArguments, EntityMatch.Mismatch(match.ExpectedCount))
                : new Response
                {
                    Id = request.Id,
                    Result = JsonSerializer.SerializeToElement(
                        new EntityHandles { Handles = [.. Enumerable.Range(10, Total).Select(Hex)] }, ProtocolJsonContext.Default.EntityHandles),
                };
        }

        if (request.Method == EntityDeletion.Method)
        {
            var handles = request.Params.Deserialize(ProtocolJsonContext.Default.EntityDeletion)!.Handles;
            List<ItemError> failed =
            [
                .. handles.Index()
                    .Where(item => item.Item == "DEAD")
                    .Select(item => new ItemError { Index = item.Index, Code = ErrorCode.NotFound, Message = "No entity has the handle DEAD, or it was erased." }),
            ];
            var result = new BatchResult { Total = handles.Count, Ok = handles.Count - failed.Count, Skipped = 0, Failed = failed, Created = [] };
            return new Response { Id = request.Id, Result = JsonSerializer.SerializeToElement(result, ProtocolJsonContext.Default.BatchResult) };
        }

        if (request.Method == EntityChanges.Method)
        {
            var changes = request.Params.Deserialize(ProtocolJsonContext.Default.EntityChanges)!.Items;
            List<ItemError> failed =
            [
                .. changes.Index()
                    .Where(item => item.Item.Handle == "DEAD")
                    .Select(item => new ItemError { Index = item.Index, Code = ErrorCode.NotFound, Message = "No entity has the handle DEAD, or it was erased." }),
            ];
            var result = new BatchResult { Total = changes.Count, Ok = changes.Count - failed.Count, Skipped = 0, Failed = failed, Created = [] };
            return new Response { Id = request.Id, Result = JsonSerializer.SerializeToElement(result, ProtocolJsonContext.Default.BatchResult) };
        }

        if (request.Method == EntityCreation.Method)
        {
            var items = request.Params.Deserialize(ProtocolJsonContext.Default.EntityCreation)!.Items;
            List<ItemError> failed =
            [
                .. items.Index()
                    .Where(item => item.Item.Layer == "Missing")
                    .Select(item => new ItemError { Index = item.Index, Code = ErrorCode.NotFound, Message = "No layer is named Missing." }),
            ];
            List<CreatedObject> created =
            [
                .. items.Index()
                    .Where(item => item.Item.Layer != "Missing")
                    .Select(item => new CreatedObject { Index = item.Index, Handle = (item.Index + 1000).ToString("X", System.Globalization.CultureInfo.InvariantCulture) }),
            ];
            var result = new BatchResult { Total = items.Count, Ok = created.Count, Skipped = 0, Failed = failed, Created = created };
            return new Response { Id = request.Id, Result = JsonSerializer.SerializeToElement(result, ProtocolJsonContext.Default.BatchResult) };
        }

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
