using System.ComponentModel;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutocadMcp.Server;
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
         "outputSchema":{"type":"object","properties":{"warnings":{"type":"array","items":{"type":"string"}}}},
         "annotations":{"readOnlyHint":true,"destructiveHint":false,"idempotentHint":true,"openWorldHint":false}}
        """;

    // What the model reads, so that a review shows each change as a readable diff (TST-04).
    private static readonly string SnapshotPath = Path.Combine(
        typeof(ToolCatalogueTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "Snapshots").Value!,
        "tools-list.json");

    // Accented letters, "+" and "'" as they are, and the same line ends on every system.
    private static readonly JsonSerializerOptions SnapshotOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;

    public void Dispose() => TestFolder.Delete(folder);

    [Fact(Timeout = LimitMs)]
    public async Task The_real_catalogue_follows_the_rules_and_fits_the_budget()
    {
        var answers = await ServerExchange.ExchangeAsync(folder, _ => { }, [Discover, List], TestContext.Current.CancellationToken);

        Assert.Empty(Problems(answers[0], answers[1]));
        Assert.Equal(ToolCatalogue.Instructions, answers[0]["instructions"]?.GetValue<string>());
        Assert.Equal(["create_entities", "delete_entities", "get_drawing_info", "get_entities", "import_blocks", "list_blocks", "list_layers", "manage_layers", "modify_entities", "new_drawing", "open_drawing", "query_entities", "save_copy", "use_drawing"], Names(answers[1]));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_real_catalogue_matches_its_snapshot()
    {
        var token = TestContext.Current.CancellationToken;
        var answers = await ServerExchange.ExchangeAsync(folder, _ => { }, [Discover, List], token);
        var snapshot = new JsonObject
        {
            ["instructions"] = answers[0]["instructions"]?.DeepClone(),
            ["tools"] = answers[1]["tools"]?.DeepClone(),
        }.ToJsonString(SnapshotOptions) + "\n";

        if (Environment.GetEnvironmentVariable("UPDATE_SNAPSHOTS") == "1")
        {
            await File.WriteAllTextAsync(SnapshotPath, snapshot, token);
            return;
        }

        // Git can check the file out with Windows line ends.
        var saved = (await File.ReadAllTextAsync(SnapshotPath, token)).ReplaceLineEndings("\n").Split('\n');
        var now = snapshot.Split('\n');
        var line = saved.Zip(now).TakeWhile(lines => lines.First == lines.Second).Count();
        Assert.True(
            saved.SequenceEqual(now),
            $"""
            The tools differ from tests/snapshots/tools-list.json at line {line + 1}:
            - {saved.ElementAtOrDefault(line)}
            + {now.ElementAtOrDefault(line)}
            If the change is intended, update the file with "UPDATE_SNAPSHOTS=1 dotnet test", then commit it.
            """);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Tools_made_with_the_SDK_can_follow_every_rule()
    {
        var answers = await ServerExchange.ExchangeAsync(folder, AddSampleTools, [Discover, List], TestContext.Current.CancellationToken);

        // The sample tools are never sent to the model: the real catalogue's test checks the budget.
        Assert.DoesNotContain(Problems(answers[0], answers[1]), problem => !problem.StartsWith("The tools and instructions use about", StringComparison.Ordinal));
        Assert.Equal(["a_tool", "b_tool", "create_entities", "delete_entities", "get_drawing_info", "get_entities", "import_blocks", "list_blocks", "list_layers", "manage_layers", "modify_entities", "new_drawing", "open_drawing", "query_entities", "save_copy", "use_drawing"], Names(answers[1]));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Older_clients_get_no_cache_fields_and_no_list_changes()
    {
        var answers = await ServerExchange.ExchangeAsync(
            folder,
            AddSampleTools,
            [
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""",
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal(JsonValueKind.False, answers[0]["capabilities"]?["tools"]?["listChanged"]?.GetValueKind());
        Assert.Equal(["a_tool", "b_tool", "create_entities", "delete_entities", "get_drawing_info", "get_entities", "import_blocks", "list_blocks", "list_layers", "manage_layers", "modify_entities", "new_drawing", "open_drawing", "query_entities", "save_copy", "use_drawing"], Names(answers[1]));
        Assert.Null(answers[1]["ttlMs"]);
        Assert.Null(answers[1]["cacheScope"]);
    }

    // SEC-02, with the real tools: a new tool that changes something must be hidden too.
    [Fact(Timeout = LimitMs)]
    public async Task Read_only_mode_lists_only_the_tools_that_read_and_refuses_the_others()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new ServerExchange(
            folder, _ => { }, settings: new Settings { AuditFolder = Path.Combine(folder, "audit"), ReadOnly = true });
        var list = await server.SendAsync(List, token);

        // Without arguments: refused for the mode, before they are checked. Without AutoCAD: the
        // read tool runs, and fails for that.
        var write = await server.SendAsync(Call(3, "delete_entities"), token);
        var read = await server.SendAsync(Call(4, "get_drawing_info"), token);

        Assert.Equal(["get_drawing_info", "get_entities", "list_blocks", "list_layers", "query_entities", "use_drawing"], Names(list!));
        Assert.Equal("readonly_mode", write!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());
        Assert.True(write["isError"]!.GetValue<bool>());
        Assert.NotEqual("readonly_mode", read!["_meta"]![ToolErrors.MetaKey]!["code"]!.GetValue<string>());

        static string Call(int id, string tool) =>
            $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{},{{{Meta}}}}}""";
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
    [InlineData("inputSchema.properties.point.pattern", "\"^a$\"", "good_tool: the server doesn't check pattern in inputSchema.")]
    [InlineData("outputSchema", null, "good_tool: no outputSchema.")]
    [InlineData("outputSchema.properties.warnings", null, "good_tool: outputSchema has no warnings.")]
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
    public void What_the_model_reads_must_fit_in_4000_tokens()
    {
        // Everything but the schema's description, which then makes 15,999 characters, then 16,000.
        var tool = JsonNode.Parse(GoodTool)!;
        tool["inputSchema"]!["description"] = "";
        var others = "good_tool".Length + "Does one thing.".Length + tool["inputSchema"]!.ToJsonString().Length
            + ToolCatalogue.Instructions.Length;
        Assert.Empty(ProblemsWith(tools => tools[0]!["inputSchema"]!["description"] = new string('a', 15_999 - others)));

        Assert.Equal(
            ["The tools and instructions use about 4000 tokens, but must use fewer than 4000."],
            ProblemsWith(tools => tools[0]!["inputSchema"]!["description"] = new string('a', 16_000 - others)));
    }

    [Fact]
    public void The_title_and_outputSchema_don_t_count_in_the_tokens() =>
        Assert.Empty(ProblemsWith(tools =>
        {
            tools[0]!["title"] = new string('a', 20_000);
            tools[0]!["outputSchema"]!["description"] = new string('a', 20_000);
        }));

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

    private static void AddSampleTools(IMcpServerBuilder server) => server.WithTools(
        [
            ToolCatalogue.Tool(typeof(SampleTools), nameof(SampleTools.B)),
            ToolCatalogue.Tool(typeof(SampleTools), nameof(SampleTools.A)),
        ]);

    private static IEnumerable<string> Names(JsonNode list) =>
        list["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>());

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

    /// <summary>The rules from SRV-02 (#28), and SRV-03 (#30) for the keywords.</summary>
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
            var keyword = tool["inputSchema"] is JsonObject schema
                ? Arguments.UnknownKeyword(JsonElement.Parse(schema.ToJsonString()))
                : null;
            Check(keyword is null, $"{name}: the server doesn't check {keyword} in inputSchema.");
            Check(tool["outputSchema"] is JsonObject, $"{name}: no outputSchema.");
            Check(
                tool["outputSchema"] is not JsonObject || tool["outputSchema"]?["properties"]?["warnings"] is JsonObject,
                $"{name}: outputSchema has no warnings.");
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

        // Estimated as characters / 4, of what a client sends the model for a direct call: OpenCode
        // sends each name, description and inputSchema, not the title, outputSchema or annotations.
        // Measured with gpt-oss:20b (LLM-01, #77), 6 tools: 788 tokens for about 1,430 estimated, so about 7
        // characters per token. The estimate is about twice what that model reads.
        var sent = tools.Sum(tool => tool!["name"]?.GetValue<string>().Length + tool["description"]?.GetValue<string>().Length
            + tool["inputSchema"]?.ToJsonString().Length ?? 0);
        var tokens = (sent + instructions.Length) / 4;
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
