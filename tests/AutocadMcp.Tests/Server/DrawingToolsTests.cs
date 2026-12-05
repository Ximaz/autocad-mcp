using System.Collections.Concurrent;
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
    private const string List = """{"jsonrpc":"2.0","id":99,"method":"tools/list"}""";

    private static readonly ListedDrawing A = new() { Id = "a1", Name = @"C:\Plans\A.dwg", Active = false };
    private static readonly ListedDrawing B = new() { Id = "b1", Name = "Drawing1.dwg", Active = true };

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;
    private readonly string pipeName = $"amcp-{Guid.NewGuid():N}";
    private readonly NamedPipeServerStream? extraPipe;
    private readonly ConcurrentQueue<Request> received = new();
    private PipeHost? plugin;

    // What the fake plugin has open. Replaced, never changed, because the plugin reads it on another thread.
    private volatile IReadOnlyList<ListedDrawing> open = [A, B];
    private DrawingInfo info = DrawingInfoTests.Samples["saved"].Info;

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

        TestFolder.Delete(folder);
    }

    [Theory(Timeout = LimitMs)]
    [MemberData(nameof(DrawingInfoTests.SampleNames), MemberType = typeof(DrawingInfoTests))]
    public async Task get_drawing_info_gives_the_plugins_summary_as_it_is(string sample)
    {
        var token = TestContext.Current.CancellationToken;
        string json;
        (info, json) = DrawingInfoTests.Samples[sample];
        await using var server = await StartAsync(token);

        await server.SendAsync(Call(2, "use_drawing", Choose("A")), token);
        var answer = (await server.SendAsync(Call(3, "get_drawing_info"), token))!;
        var tools = (await server.SendAsync(List, token))!;

        var request = received.Last();
        Assert.Equal(DrawingInfo.Method, request.Method);
        Assert.Equal("{}", request.Params.GetRawText());
        Assert.Equal((A.Id, 120_000), (request.DrawingId, request.TimeoutMs));

        // The same JSON in both, with "." in numbers whatever the culture.
        Assert.Null(answer["isError"]);
        var text = Text(answer);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), answer["structuredContent"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(text)));

        // The pipe's JSON has \u00E7 for "ç", but the model reads the letter itself.
        Assert.DoesNotContain(@"\u", text, StringComparison.Ordinal);

        var schema = tools["tools"]!.AsArray().Single(tool => tool!["name"]!.GetValue<string>() == "get_drawing_info")!["outputSchema"]!;
        Assert.Null(Arguments.Check(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json),
            JsonElement.Parse(schema.ToJsonString())));
    }

    // SRV-12: the AI never works in a drawing that the user didn't name.
    [Fact(Timeout = LimitMs)]
    public async Task Without_a_drawing_a_tool_that_uses_one_is_refused_before_reaching_AutoCAD()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var refused = (await server.SendAsync(Call(2, "get_drawing_info"), token))!;
        Assert.Empty(received);
        var listed = (await server.SendAsync(Call(3, "use_drawing"), token))!;

        Assert.Equal("no_drawing", Code(refused));
        Assert.StartsWith(
            "This conversation has no drawing yet, so nothing was done. If the user named a drawing",
            Text(refused),
            StringComparison.Ordinal);

        // use_drawing works without one, and without arguments it changes nothing.
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"openDrawings":[{"name":"C:\\Plans\\A.dwg","active":false},{"name":"Drawing1.dwg","active":true}]}"""),
            listed["structuredContent"]));
        Assert.Null(Assert.Single(received).DrawingId);
        Assert.Equal("no_drawing", Code((await server.SendAsync(Call(4, "get_drawing_info"), token))!));
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(@"C:\Plans\A.dwg", "a1")]
    [InlineData(@"c:\plans\a.DWG", "a1")]
    [InlineData("A.dwg", "a1")]
    [InlineData("a", "a1")]
    [InlineData("Drawing1", "b1")]
    [InlineData("SELECTED", "b1")]
    public async Task use_drawing_takes_a_path_a_name_or_selected(string wanted, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        var answer = (await server.SendAsync(Call(2, "use_drawing", Choose(wanted)), token))!;
        await server.SendAsync(Call(3, "get_drawing_info"), token);

        Assert.Equal(expected == A.Id ? A.Name : B.Name, answer["structuredContent"]!["drawing"]!.GetValue<string>());
        Assert.Null(answer["structuredContent"]!["closed"]);
        Assert.Equal(expected, received.Last().DrawingId);
    }

    [Fact(Timeout = LimitMs)]
    public async Task use_drawing_refuses_a_name_that_matches_no_open_drawing_or_several()
    {
        var token = TestContext.Current.CancellationToken;
        open = [A, B, new ListedDrawing { Id = "c1", Name = "D:/Old/A.dwg", Active = false }];
        await using var server = await StartAsync(token);

        var unknown = (await server.SendAsync(Call(2, "use_drawing", Choose("Z")), token))!;
        var several = (await server.SendAsync(Call(3, "use_drawing", Choose("A.dwg")), token))!;
        open = [];
        var closed = (await server.SendAsync(Call(4, "use_drawing", Choose("Z")), token))!;
        var none = (await server.SendAsync(Call(5, "use_drawing", Choose("selected")), token))!;
        var after = (await server.SendAsync(Call(6, "get_drawing_info"), token))!;

        Assert.Equal(["validation_failed", "validation_failed", "validation_failed"], new[] { unknown, several, closed }.Select(Code));
        Assert.Equal(
            """No open drawing is named "Z". The open drawings are: C:\Plans\A.dwg, Drawing1.dwg, D:/Old/A.dwg. """
            + "If the drawing the user wants isn't open, ask them to open it. Correct the arguments, then try again.",
            Text(unknown));
        Assert.Equal(
            """Several open drawings are named "A.dwg": C:\Plans\A.dwg, D:/Old/A.dwg. """
            + "Give the full path of the one the user wants. Correct the arguments, then try again.",
            Text(several));
        Assert.StartsWith(
            """No open drawing is named "Z". No drawing is open in AutoCAD. If""", Text(closed), StringComparison.Ordinal);
        Assert.Equal(
            ("not_ready", "No drawing is open in AutoCAD. Only the user can fix this, so tell them."), (Code(none), Text(none)));

        // Nothing was chosen.
        Assert.Equal("no_drawing", Code(after));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Each_conversation_keeps_its_own_drawing()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);

        await server.SendAsync(Call(2, "use_drawing", Choose("A"), "s1"), token);
        await server.SendAsync(Call(3, "use_drawing", Choose("selected"), "s2"), token);
        var unnamed = (await server.SendAsync(Call(4, "get_drawing_info"), token))!;

        // Without OpenCode's ID, the whole server is one conversation.
        await server.SendAsync(Call(5, "use_drawing", Choose("Drawing1")), token);

        // The user selects A: that changes nothing.
        open = [A with { Active = true }, B with { Active = false }];
        received.Clear();
        foreach (var (id, session) in new[] { (6, "s1"), (7, "s2"), (8, null), (9, "s1") })
        {
            Assert.Null((await server.SendAsync(Call(id, "get_drawing_info", session: session), token))!["isError"]);
        }

        Assert.Equal("no_drawing", Code(unnamed));
        Assert.Equal([A.Id, B.Id, B.Id, A.Id], received.Select(request => request.DrawingId));
    }

    [Fact(Timeout = LimitMs)]
    public async Task If_the_drawing_was_closed_each_call_is_refused_until_the_user_chooses_another()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(token);
        await server.SendAsync(Call(2, "use_drawing", Choose("A")), token);

        open = [B];
        var refused = (await server.SendAsync(Call(3, "get_drawing_info"), token))!;
        var listed = (await server.SendAsync(Call(4, "use_drawing"), token))!;
        var again = (await server.SendAsync(Call(5, "get_drawing_info"), token))!;
        await server.SendAsync(Call(6, "use_drawing", Choose("selected")), token);
        var chosen = (await server.SendAsync(Call(7, "get_drawing_info"), token))!;

        Assert.Equal("drawing_closed", Code(refused));
        Assert.Equal(
            @"The drawing C:\Plans\A.dwg, which this conversation works in, was closed in AutoCAD, so nothing was done. "
            + "Ask the user which drawing to use now, then call use_drawing.",
            Text(refused));
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"drawing":"C:\\Plans\\A.dwg","closed":true,"openDrawings":[{"name":"Drawing1.dwg","active":true}]}"""),
            listed["structuredContent"]));
        Assert.Equal("drawing_closed", Code(again));
        Assert.Null(chosen["isError"]);
        Assert.Equal(B.Id, received.Last().DrawingId);
    }

    private static string Call(int id, string tool, string arguments = "{}", string? session = null)
    {
        var parameters = new JsonObject { ["name"] = tool, ["arguments"] = JsonNode.Parse(arguments) };
        if (session is not null)
        {
            parameters["_meta"] = new JsonObject { [Conversations.SessionKey] = session };
        }

        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = parameters }.ToJsonString();
    }

    private static string Choose(string drawing) => new JsonObject { ["drawing"] = drawing }.ToJsonString();

    private static string Text(JsonNode answer) => answer["content"]![0]!["text"]!.GetValue<string>();

    private static string Code(JsonNode answer) => answer["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>();

    // Like the real plugin: a request for a drawing that isn't open is refused.
    private async Task<ServerExchange> StartAsync(CancellationToken token)
    {
        plugin = new PipeHost(
            pipeName,
            PipeHostTests.Ack,
            (request, _, _) =>
            {
                received.Enqueue(request);
                return Task.FromResult(request.Method switch
                {
                    DrawingList.Method => new Response
                    {
                        Id = request.Id,
                        Result = JsonSerializer.SerializeToElement(new DrawingList { Drawings = open }, ProtocolJsonContext.Default.DrawingList),
                    },
                    DrawingInfo.Method when open.Any(drawing => drawing.Id == request.DrawingId) => new Response
                    {
                        Id = request.Id,
                        Result = JsonSerializer.SerializeToElement(info, ProtocolJsonContext.Default.DrawingInfo),
                    },
                    _ => Response.Failure(request.Id, ErrorCode.DrawingClosed, "The request's drawing isn't open in AutoCAD."),
                });
            },
            _ => { });
        plugin.Start();
        var server = new ServerExchange(folder, _ => { }, () => pipeName);
        await server.SendAsync(ServerExchange.Initialize, token);
        await server.SendAsync(ServerExchange.Initialized, token);
        return server;
    }
}
