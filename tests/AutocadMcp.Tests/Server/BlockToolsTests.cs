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

    // What the fake plugin answers to import_blocks.
    private ImportedBlocks imported = new() { Imported = ["Disjoncteur"], Skipped = ["Prise"] };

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

    [Fact(Timeout = LimitMs)]
    public async Task import_blocks_sends_the_path_in_normal_form_to_the_conversations_drawing_and_gives_the_names()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(
            Call(3, "import_blocks", """{"path":"c:/Symboles/./elec.dwg","blocks":["Disjoncteur","Prise"],"replaceExisting":true}"""), token);
        var defaults = await server.SendAsync(
            Call(4, "import_blocks", """{"path":"C:\\Symboles\\Disjoncteur.dwg","wholeDrawing":true}"""), token);

        var requests = received.Where(request => request.Method == BlockImport.Method).ToList();
        Assert.Equal(["d1", "d1"], requests.Select(request => request.DrawingId));
        Assert.Equal(
            """{"path":"C:\\Symboles\\elec.dwg","blocks":["Disjoncteur","Prise"],"wholeDrawing":false,"replaceExisting":true}""",
            requests[0].Params.GetRawText());
        Assert.Equal(
            """{"path":"C:\\Symboles\\Disjoncteur.dwg","wholeDrawing":true,"replaceExisting":false}""",
            requests[1].Params.GetRawText());
        Assert.Null(answer!["isError"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"imported":["Disjoncteur"],"skipped":["Prise"]}"""), answer["structuredContent"]));
        Assert.Null(defaults!["isError"]);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_long_list_of_names_is_cut_with_the_counts()
    {
        imported = new ImportedBlocks
        {
            Imported = [.. Enumerable.Range(0, 70).Select(i => $"Symbole {i}")],
            Skipped = [.. Enumerable.Range(0, 10).Select(i => $"Existant {i}")],
        };
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "import_blocks", """{"path":"C:\\Symboles\\elec.dwg"}"""), token);

        var result = answer!["structuredContent"]!;
        Assert.Equal(Results.MaxRows, result["imported"]!.AsArray().Count);
        Assert.Equal("Symbole 49", result["imported"]![49]!.GetValue<string>());
        Assert.Empty(result["skipped"]!.AsArray());
        Assert.Equal("Only 50 of the 80 names are listed: 70 imported, 10 skipped.", result["note"]!.GetValue<string>());
        Assert.InRange(Encoding.UTF8.GetByteCount(result.ToJsonString()), 1, Results.MaxTextBytes);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData("""{}""")]
    [InlineData("""{"path":"elec.dwg"}""")]
    [InlineData("""{"path":"\\\\server\\share\\elec.dwg"}""")]
    [InlineData("""{"path":"C:\\Symboles\\elec.dxf"}""")]
    [InlineData("""{"path":"C:\\Symboles\\elec.dwg","blocks":["A"],"wholeDrawing":true}""")]
    [InlineData("""{"path":"C:\\Symboles\\elec.dwg","blocks":[]}""")]
    [InlineData("""{"path":"C:\\Symboles\\elec.dwg","blocks":[null]}""")]
    [InlineData("""{"path":"C:\\Symboles\\elec.dwg","blocks":[""]}""")]
    [InlineData("""{"path":"C:\\Symboles\\elec.dwg","replace":true}""")]
    public async Task Imports_with_a_path_or_arguments_that_dont_fit_are_refused_before_reaching_AutoCAD(string arguments)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = await server.SendAsync(Call(3, "import_blocks", arguments), token);

        Assert.Equal("validation_failed", answer!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(received, request => request.Method == BlockImport.Method);
    }

    [Fact(Timeout = LimitMs)]
    public async Task With_allowed_folders_a_library_must_be_in_one()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(
            token, new Settings { AuditFolder = Path.Combine(folder, "audit"), AllowedFolders = [@"D:\Bibliothèque"] });

        var outside = await server.SendAsync(Call(3, "import_blocks", """{"path":"C:\\Symboles\\elec.dwg"}"""), token);
        var inside = await server.SendAsync(Call(4, "import_blocks", """{"path":"d:\\bibliothèque\\elec.dwg"}"""), token);

        Assert.Equal(
            "C:\\Symboles\\elec.dwg isn't in a folder that this server may use: D:\\Bibliothèque. Correct the arguments, then try again.",
            outside!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Null(inside!["isError"]);
        Assert.Equal("""{"path":"D:\\biblioth\u00E8que\\elec.dwg","wholeDrawing":false,"replaceExisting":false}""", received.Last().Params.GetRawText());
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
    private Response Answer(Request request)
    {
        if (request.Method == BlockImport.Method)
        {
            return new Response { Id = request.Id, Result = JsonSerializer.SerializeToElement(imported, ProtocolJsonContext.Default.ImportedBlocks) };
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

    private async Task<ServerExchange> StartAsync(CancellationToken token, Settings? settings = null)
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
        var server = new ServerExchange(folder, _ => { }, () => pipeName, settings);
        await server.SendAsync(ServerExchange.Initialize, token);
        await server.SendAsync(ServerExchange.Initialized, token);
        await server.SendAsync(Call(2, "use_drawing", """{"drawing":"selected"}"""), token);
        return server;
    }
}
