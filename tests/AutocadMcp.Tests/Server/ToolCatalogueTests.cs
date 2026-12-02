using System.ComponentModel;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutocadMcp.Server;
using AutocadMcp.Shared;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

public sealed partial class ToolCatalogueTests : IDisposable
{
    private const int LimitMs = 60_000;

    private const string Meta = """
        "_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}
        """;

    private const string Discover = """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{""" + Meta + "}}";
    private const string List = """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{""" + Meta + "}}";

    private const string GoodTool = """
        {"name":"good_tool","title":"Good tool","description":"Does one thing.",
         "inputSchema":{"type":"object","properties":{"point":{"type":["object","null"],"properties":{},"additionalProperties":false}},"additionalProperties":false},
         "outputSchema":{"type":"object"},
         "annotations":{"readOnlyHint":true,"destructiveHint":false,"idempotentHint":true,"openWorldHint":false}}
        """;

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact(Timeout = LimitMs)]
    public async Task The_real_catalogue_follows_the_rules_and_fits_the_budget()
    {
        var answers = await ExchangeAsync(_ => { }, [Discover, List], TestContext.Current.CancellationToken);

        Assert.Empty(Problems(answers[0], answers[1]));
        Assert.Equal(ToolCatalogue.Instructions, answers[0]["instructions"]?.GetValue<string>());
    }

    [Fact(Timeout = LimitMs)]
    public async Task Tools_made_with_the_SDK_can_follow_every_rule()
    {
        var answers = await ExchangeAsync(AddSampleTools, [Discover, List], TestContext.Current.CancellationToken);

        Assert.Empty(Problems(answers[0], answers[1]));
        Assert.Equal(
            ["a_tool", "b_tool"],
            answers[1]["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>()));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Older_clients_get_no_cache_fields_and_no_list_changes()
    {
        var answers = await ExchangeAsync(
            AddSampleTools,
            [
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""",
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal(JsonValueKind.False, answers[0]["capabilities"]?["tools"]?["listChanged"]?.GetValueKind());
        Assert.Equal(2, answers[1]["tools"]!.AsArray().Count);
        Assert.Null(answers[1]["ttlMs"]);
        Assert.Null(answers[1]["cacheScope"]);
    }

    [Fact]
    public void A_good_tool_has_no_problems() => Assert.Empty(ProblemsWith(_ => { }));

    [Theory]
    [InlineData("name", "\"Good-Tool\"", "Good-Tool: the name isn't snake_case.")]
    [InlineData("title", null, "good_tool: no title.")]
    [InlineData("description", null, "good_tool: no description, or more than 400 characters.")]
    [InlineData("inputSchema.type", "\"string\"", "good_tool: inputSchema isn't an object.")]
    [InlineData("inputSchema.additionalProperties", null, "good_tool: an object in inputSchema allows other properties.")]
    [InlineData("inputSchema.properties.point.additionalProperties", "true", "good_tool: an object in inputSchema allows other properties.")]
    [InlineData("outputSchema", null, "good_tool: no outputSchema.")]
    [InlineData("annotations.readOnlyHint", null, "good_tool: readOnlyHint isn't set.")]
    [InlineData("annotations.destructiveHint", null, "good_tool: destructiveHint isn't set.")]
    [InlineData("annotations.idempotentHint", null, "good_tool: idempotentHint isn't set.")]
    [InlineData("annotations.openWorldHint", "true", "good_tool: openWorldHint isn't false.")]
    public void Each_rule_finds_its_problem(string path, string? value, string problem)
    {
        var problems = ProblemsWith(tools =>
        {
            var parts = path.Split('.');
            var parent = parts[..^1].Aggregate(tools[0]!, (node, part) => node[part]!).AsObject();
            parent.Remove(parts[^1]);
            if (value is not null)
            {
                parent[parts[^1]] = JsonNode.Parse(value);
            }
        });

        Assert.Equal([problem], problems);
    }

    [Fact]
    public void A_description_can_have_400_characters_but_not_more()
    {
        Assert.Empty(ProblemsWith(tools => tools[0]!["description"] = new string('a', 400)));
        Assert.Equal(
            ["good_tool: no description, or more than 400 characters."],
            ProblemsWith(tools => tools[0]!["description"] = new string('a', 401)));
    }

    [Fact]
    public void The_tools_must_be_sorted_by_name()
    {
        var problems = ProblemsWith(tools =>
        {
            var other = JsonNode.Parse(GoodTool)!;
            other["name"] = "a_tool";
            tools.Add(other);
        });

        Assert.Equal(["The tools aren't sorted by name."], problems);
    }

    [Fact]
    public void The_whole_catalogue_must_fit_in_4000_tokens()
    {
        // Everything but the title, which then makes 15,999 characters, then 16,000.
        var others = new JsonArray(JsonNode.Parse(GoodTool)).ToJsonString().Length - "Good tool".Length
            + ToolCatalogue.Instructions.Length;
        Assert.Empty(ProblemsWith(tools => tools[0]!["title"] = new string('a', 15_999 - others)));

        Assert.Equal(
            ["The tools and instructions use about 4000 tokens, but must use fewer than 4000."],
            ProblemsWith(tools => tools[0]!["title"] = new string('a', 16_000 - others)));
    }

    [Fact]
    public void The_server_must_say_how_to_cache_the_list_and_that_it_never_changes()
    {
        var discover = JsonNode.Parse("""{"capabilities":{"tools":{}},"instructions":""}""")!;
        var list = JsonNode.Parse("""{"tools":[],"ttlMs":3599999,"cacheScope":"private"}""")!;

        Assert.Equal(
            [
                "There are no instructions.",
                "listChanged isn't false.",
                "cacheScope isn't public.",
                "ttlMs is less than 1 hour.",
            ],
            Problems(discover, list));
    }

    private static void AddSampleTools(IMcpServerBuilder server)
    {
        // WithTools<T> has no option to disallow other properties, so these are made one by one.
        var options = new McpServerToolCreateOptions
        {
            SchemaCreateOptions = new AIJsonSchemaCreateOptions
            {
                TransformOptions = new AIJsonSchemaTransformOptions { DisallowAdditionalProperties = true },
            },
        };
        server.WithTools(
            [
                McpServerTool.Create(typeof(SampleTools).GetMethod(nameof(SampleTools.B))!, target: null, options),
                McpServerTool.Create(typeof(SampleTools).GetMethod(nameof(SampleTools.A))!, target: null, options),
            ]);
    }

    private static List<string> ProblemsWith(Action<JsonArray> change)
    {
        var discover = new JsonObject
        {
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["instructions"] = ToolCatalogue.Instructions,
        };
        var tools = new JsonArray(JsonNode.Parse(GoodTool));
        var list = new JsonObject { ["tools"] = tools, ["ttlMs"] = 3_600_000L, ["cacheScope"] = "public" };
        change(tools);
        return Problems(discover, list);
    }

    /// <summary>The rules from SRV-02 (#28).</summary>
    private static List<string> Problems(JsonNode discover, JsonNode list)
    {
        var problems = new List<string>();
        var instructions = discover["instructions"]?.GetValue<string>() ?? "";
        Check(instructions.Length > 0, "There are no instructions.");
        Check(discover["capabilities"]?["tools"]?["listChanged"]?.GetValueKind() == JsonValueKind.False, "listChanged isn't false.");
        Check(list["cacheScope"]?.GetValue<string>() == "public", "cacheScope isn't public.");
        Check(list["ttlMs"]?.GetValue<long>() >= 3_600_000, "ttlMs is less than 1 hour.");

        var tools = list["tools"]!.AsArray();
        var names = tools.Select(tool => tool!["name"]?.GetValue<string>() ?? "").ToList();
        Check(names.SequenceEqual(names.Order(StringComparer.Ordinal)), "The tools aren't sorted by name.");
        foreach (var (tool, name) in tools.Zip(names))
        {
            Check(SnakeCase().IsMatch(name), $"{name}: the name isn't snake_case.");
            Check(tool!["title"]?.GetValue<string>() is { Length: > 0 }, $"{name}: no title.");
            Check(
                tool["description"]?.GetValue<string>() is { Length: > 0 and <= 400 },
                $"{name}: no description, or more than 400 characters.");
            Check(tool["inputSchema"]?["type"]?.GetValue<string>() == "object", $"{name}: inputSchema isn't an object.");
            Check(Closed(tool["inputSchema"]), $"{name}: an object in inputSchema allows other properties.");
            Check(tool["outputSchema"] is JsonObject, $"{name}: no outputSchema.");
            foreach (var hint in (string[])["readOnlyHint", "destructiveHint", "idempotentHint"])
            {
                Check(
                    tool["annotations"]?[hint]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
                    $"{name}: {hint} isn't set.");
            }

            Check(
                tool["annotations"]?["openWorldHint"]?.GetValueKind() == JsonValueKind.False,
                $"{name}: openWorldHint isn't false.");
        }

        // Estimated as characters / 4.
        var tokens = (tools.ToJsonString().Length + instructions.Length) / 4;
        Check(tokens < 4000, $"The tools and instructions use about {tokens} tokens, but must use fewer than 4000.");
        return problems;

        void Check(bool ok, string problem)
        {
            if (!ok)
            {
                problems.Add(problem);
            }
        }
    }

    /// <summary>True if every object in the schema refuses the properties it doesn't list.</summary>
    private static bool Closed(JsonNode? schema) => schema switch
    {
        JsonObject node => (!IsObject(node["type"]) || node["additionalProperties"]?.GetValueKind() == JsonValueKind.False)
            && node.All(property => Closed(property.Value)),
        JsonArray nodes => nodes.All(Closed),
        _ => true,
    };

    private static bool IsObject(JsonNode? type) => type switch
    {
        JsonValue value => value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() == "object",
        JsonArray types => types.Any(IsObject),
        _ => false,
    };

    [GeneratedRegex("^[a-z0-9_]+$")]
    private static partial Regex SnakeCase();

    /// <summary>Sends the messages one at a time, and returns each request's result.</summary>
    private async Task<List<JsonNode>> ExchangeAsync(
        Action<IMcpServerBuilder> addTools, string[] messages, CancellationToken token)
    {
        var input = new Pipe();
        var output = new Pipe();
        var run = ServerHost.RunAsync(
            new LogFile("server", folder, 1, TimeProvider.System),
            server => addTools(server.WithStreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream())));
        using var answers = new StreamReader(output.Reader.AsStream());
        var results = new List<JsonNode>();
        try
        {
            foreach (var message in messages)
            {
                await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), token);
                if (JsonNode.Parse(message)!["id"] is not null)
                {
                    var answer = await answers.ReadLineAsync(token);
                    results.Add(JsonNode.Parse(answer!)!["result"] ?? throw new InvalidOperationException(answer));
                }
            }
        }
        finally
        {
            // Before Dispose deletes the folder of the server's log.
            await input.Writer.CompleteAsync();
            await run.WaitAsync(token);
        }

        return results;
    }

    private static class SampleTools
    {
        internal sealed record Point(double X, double Y);

        [McpServerTool(
            Name = "a_tool", Title = "A tool", ReadOnly = true, Destructive = false, Idempotent = true,
            OpenWorld = false, UseStructuredContent = true)]
        [Description("Returns the point.")]
        public static Point A(Point point) => new(point.X, point.Y);

        [McpServerTool(
            Name = "b_tool", Title = "B tool", ReadOnly = false, Destructive = true, Idempotent = false,
            OpenWorld = false, UseStructuredContent = true)]
        [Description("Returns the points.")]
        public static Point[] B(IReadOnlyList<Point> points) => [.. points];
    }
}
