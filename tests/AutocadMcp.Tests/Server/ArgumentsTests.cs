using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Server;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

public sealed class ArgumentsTests : IDisposable
{
    private const int LimitMs = 60_000;

    private const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";

    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    // One argument, "v", with this schema, and this value. Null if the value is valid.
    [Theory]
    [InlineData("""{"type":"string"}""", "\"a\"", null)]
    [InlineData("""{"type":"string"}""", "1", "v: must be a string (got 1)")]
    [InlineData("""{"type":"number"}""", "-1.5", null)]
    [InlineData("""{"type":"number"}""", "\"1\"", "v: must be a number (got \"1\")")]
    [InlineData("""{"type":"integer"}""", "-2", null)]
    [InlineData("""{"type":"integer"}""", "2.5", "v: must be an integer (got 2.5)")]
    [InlineData("""{"type":"integer"}""", "2.0", "v: must be an integer (got 2.0)")]
    [InlineData("""{"type":"boolean"}""", "false", null)]
    [InlineData("""{"type":"boolean"}""", "\"true\"", "v: must be true or false (got \"true\")")]
    [InlineData("""{"type":"object"}""", "{}", null)]
    [InlineData("""{"type":"object"}""", "[]", "v: must be an object (got [])")]
    [InlineData("""{"type":"array"}""", "[]", null)]
    [InlineData("""{"type":"array"}""", "{}", "v: must be an array (got {})")]
    [InlineData("""{"type":["string","null"]}""", "null", null)]
    [InlineData("""{"type":["string","null"]}""", "1", "v: must be a string or null (got 1)")]
    [InlineData("""{"type":"string","enum":["Circle","Square"]}""", "\"Square\"", null)]
    [InlineData("""{"type":"string","enum":["Circle","Square"]}""", "\"square\"", "v: must be one of \"Circle\", \"Square\" (got \"square\")")]
    [InlineData("""{"type":"string","enum":["Circle","Square"]}""", "1", "v: must be a string (got 1)")]
    [InlineData("""{"type":"number","minimum":0.5}""", "0.5", null)]
    [InlineData("""{"type":"number","minimum":0.5}""", "0.25", "v: must be at least 0.5 (got 0.25)")]
    [InlineData("""{"type":"integer","maximum":10}""", "10", null)]
    [InlineData("""{"type":"integer","maximum":10}""", "11", "v: must be at most 10 (got 11)")]
    [InlineData("""{"type":"number"}""", "1e308", null)]
    [InlineData("""{"type":"number"}""", "1e400", "v: must be a finite number (got 1e400)")]
    [InlineData("""{"type":"number"}""", "-1e400", "v: must be a finite number (got -1e400)")]
    [InlineData("""{"type":"string","minLength":1}""", "\"a\"", null)]
    [InlineData("""{"type":"string","minLength":1}""", "\"\"", "v: length must be at least 1 (got 0)")]
    [InlineData("""{"type":"string","maxLength":3}""", "\"abc\"", null)]
    [InlineData("""{"type":"string","maxLength":3}""", "\"abcd\"", "v: length must be at most 3 (got 4)")]
    [InlineData("""{"type":"string","maxLength":3}""", "\"😀😀\"", "v: length must be at most 3 (got 4)")]
    [InlineData("""{"type":"array","minItems":1}""", "[1]", null)]
    [InlineData("""{"type":"array","minItems":1}""", "[]", "v: item count must be at least 1 (got 0)")]
    [InlineData("""{"type":"array","maxItems":2}""", "[1,2]", null)]
    [InlineData("""{"type":"array","maxItems":2}""", "[1,2,3]", "v: item count must be at most 2 (got 3)")]
    [InlineData("""{"type":"array","items":{"type":"number"}}""", "[1,2]", null)]
    [InlineData("""{"type":"array","items":{"type":"number"}}""", "[1,\"2\"]", "v[1]: must be a number (got \"2\")")]
    [InlineData("""{}""", "[{\"a\":1e400}]", "v[0].a: must be a finite number (got 1e400)")]
    public void Each_rule_accepts_or_refuses_a_value(string schema, string value, string? problem) =>
        Assert.Equal(problem, Check($$"""{"v":{{value}}}""", $$$"""{"type":"object","properties":{"v":{{{schema}}}}}"""));

    [Theory]
    [InlineData("""{"a":1}""", null)]
    [InlineData("""{}""", "a: is required")]
    [InlineData("""{"a":1,"b":2}""", "b: is not a known argument")]
    [InlineData("""{"a":1,"c":{"d":1}}""", null)]
    [InlineData("""{"a":1,"c":{"d":1,"e":2}}""", "c.e: is not a known argument")]
    [InlineData("""{"a":1,"c":{}}""", "c.d: is required")]
    public void Objects_need_their_required_properties_and_refuse_unknown_ones(string arguments, string? problem) =>
        Assert.Equal(
            problem,
            Check(
                arguments,
                """
                {"type":"object","properties":{"a":{"type":"number"},
                 "c":{"type":"object","properties":{"d":{"type":"number"}},"required":["d"],"additionalProperties":false}},
                 "required":["a"],"additionalProperties":false}
                """));

    [Fact]
    public void Without_additionalProperties_false_other_properties_are_allowed_but_still_limited()
    {
        const string schema = """{"type":"object","properties":{}}""";

        Assert.Null(Check("""{"other":[1,"a"]}""", schema));
        Assert.Equal("other: must be a finite number (got 1e400)", Check("""{"other":1e400}""", schema));
    }

    [Fact]
    public void Strings_and_arrays_have_limits_even_if_their_schema_allows_more()
    {
        Assert.Null(Check($$"""{"v":"{{new string('a', 10_000)}}"}""", """{"type":"object","properties":{"v":{"type":"string"}}}"""));
        Assert.Equal(
            "v: length must be at most 10000 (got 10001)",
            Check($$"""{"v":"{{new string('a', 10_001)}}"}""", """{"type":"object","properties":{"v":{"type":"string","maxLength":20000}}}"""));

        var items = string.Join(",", Enumerable.Repeat("0", 100_000));
        Assert.Null(Check($$"""{"v":[{{items}}]}""", """{"type":"object","properties":{"v":{"type":"array"}}}"""));
        Assert.Equal(
            "v: item count must be at most 100000 (got 100001)",
            Check($$"""{"v":[{{items}},0]}""", """{"type":"object","properties":{"v":{"type":"array","maxItems":200000}}}"""));
    }

    [Fact]
    public void Every_problem_is_listed_up_to_10_with_the_path_of_each_field()
    {
        const string schema = """
            {"type":"object","properties":{"items":{"type":"array","items":{"type":"object",
             "properties":{"radius":{"type":"number","minimum":0}},"required":["radius"],"additionalProperties":false}}},
             "required":["items"],"additionalProperties":false}
            """;

        Assert.Equal(
            "items[1].radius: must be at least 0 (got -2); items[2].radius: is required; other: is not a known argument",
            Check("""{"items":[{"radius":1},{"radius":-2},{}],"other":0}""", schema));

        var many = string.Join(",", Enumerable.Repeat("""{"radius":-1}""", 12));
        Assert.Equal(
            string.Join("; ", Enumerable.Range(0, 10).Select(i => $"items[{i}].radius: must be at least 0 (got -1)"))
            + "; and 2 more problems",
            Check($$"""{"items":[{{many}}]}""", schema));
    }

    [Fact]
    public void Long_values_and_names_are_shortened()
    {
        var name = new string('n', 50);
        Assert.Equal(
            $"v: must be a number (got \"{new string('a', 39)}...); {new string('n', 40)}...: is not a known argument",
            Check(
                $$"""{"v":"{{new string('a', 50)}}","{{name}}":1}""",
                """{"type":"object","properties":{"v":{"type":"number"}},"additionalProperties":false}"""));
    }

    [Fact]
    public void No_arguments_are_like_an_empty_object()
    {
        const string schema = """{"type":"object","properties":{"a":{"type":"number"}},"required":["a"]}""";

        Assert.Equal("a: is required", Arguments.Check(null, JsonElement.Parse(schema)));
        Assert.Null(Arguments.Check(null, JsonElement.Parse("""{"type":"object","properties":{}}""")));
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string","maxLength":2,"description":"d","default":null}}}""", null)]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string","pattern":"^a$"}}}""", "pattern")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"array","items":{"exclusiveMinimum":0}}}}""", "exclusiveMinimum")]
    [InlineData("""{"type":"object","$defs":{}}""", "$defs")]
    public void Unknown_keywords_are_found_at_any_depth(string schema, string? keyword) =>
        Assert.Equal(keyword, Arguments.UnknownKeyword(JsonElement.Parse(schema)));

    [Fact(Timeout = LimitMs)]
    public async Task Invalid_arguments_never_reach_the_tool()
    {
        var tools = new SampleTools();

        var answers = await ServerExchange.ExchangeAsync(
            folder,
            server => server.WithTools([ServerExchange.Tool(typeof(SampleTools), nameof(SampleTools.Draw), tools)]),
            [
                Initialize,
                Initialized,
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"draw","arguments":{"radius":-2,"layer":"0","colour":1}}}""",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"draw"}}""",
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal(0, tools.Calls);
        Assert.Equal(
            "radius: must be at least 0 (got -2); colour: is not a known argument. Correct the arguments, then try again.",
            Text(answers[1]));
        Assert.Equal("validation_failed", answers[1]["_meta"]?[ToolErrors.MetaKey]?["code"]?.GetValue<string>());
        Assert.Equal("radius: is required; layer: is required. Correct the arguments, then try again.", Text(answers[2]));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Valid_arguments_reach_the_tool()
    {
        var tools = new SampleTools();

        var answers = await ServerExchange.ExchangeAsync(
            folder,
            server => server.WithTools([ServerExchange.Tool(typeof(SampleTools), nameof(SampleTools.Draw), tools)]),
            [
                Initialize,
                Initialized,
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"draw","arguments":{"radius":2.5,"layer":"0"}}}""",
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal(1, tools.Calls);
        Assert.NotEqual(true, answers[1]["isError"]?.GetValue<bool>());
        Assert.Equal("2.5 on 0", Text(answers[1]));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_tool_without_arguments_refuses_any()
    {
        var tools = new SampleTools();

        var answers = await ServerExchange.ExchangeAsync(
            folder,
            server => server.WithTools([ServerExchange.Tool(typeof(SampleTools), nameof(SampleTools.Count), tools)]),
            [
                Initialize,
                Initialized,
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"count","arguments":{"drawing":"a.dwg"}}}""",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"count","arguments":{}}}""",
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal("drawing: is not a known argument. Correct the arguments, then try again.", Text(answers[1]));
        Assert.Equal("1", Text(answers[2]));
    }

    private static string? Check(string arguments, string schema) =>
        Arguments.Check(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments),
            JsonElement.Parse(schema));

    private static string Text(JsonNode result) => result["content"]![0]!["text"]!.GetValue<string>();

    private sealed class SampleTools
    {
        public int Calls { get; private set; }

        [McpServerTool(Name = "draw")]
        public string Draw([Range(0, 1000)] double radius, [MaxLength(255)] string layer)
        {
            Calls++;
            return $"{radius.ToString(CultureInfo.InvariantCulture)} on {layer}";
        }

        [McpServerTool(Name = "count")]
        public int Count() => ++Calls;
    }
}
