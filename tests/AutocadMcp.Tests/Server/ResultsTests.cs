using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using AutocadMcp.Server;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

// SRV-06. CI also runs these tests in fr-FR, where numbers would be written 1,5.
public sealed class ResultsTests : IDisposable
{
    private const int LimitMs = 60_000;
    private const string AuditWarning = "The audit log couldn't be written.";

    // Warnings are never cut, even when they are longer than a result can be.
    private static readonly string LongWarning = new string('é', 5_000) + ".";

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;

    public void Dispose() => TestFolder.Delete(folder);

    [Fact(Timeout = LimitMs)]
    public async Task A_long_list_gives_pages_that_fit_in_4_KB()
    {
        var token = TestContext.Current.CancellationToken;

        var first = await CallAsync("list", """{"offset":0,"layerLength":60}""", token);
        var page = Page(first);
        var returned = page["returned"]!.GetValue<int>();

        Assert.InRange(Encoding.UTF8.GetByteCount(Text(first)), 1, Results.MaxTextBytes);
        Assert.Equal(10_000, page["total"]!.GetValue<int>());
        Assert.InRange(returned, 2, Results.MaxRows - 1);
        Assert.Equal(returned, page["rows"]!.AsArray().Count);
        Assert.Equal(returned, page["nextOffset"]!.GetValue<int>());
        Assert.Equal(
            $"Rows 1 to {returned} of 10000. To see more, call again with offset {returned}.",
            page["note"]!.GetValue<string>());

        var next = Page(await CallAsync("list", $$"""{"offset":{{returned}},"layerLength":60}""", token));
        Assert.Equal($"{returned:X}", next["rows"]![0]!["handle"]!.GetValue<string>());

        // The last page has nothing more to say.
        var last = Page(await CallAsync("list", """{"offset":9995,"layerLength":0}""", token));
        Assert.Equal(5, last["returned"]!.GetValue<int>());
        Assert.Null(last["nextOffset"]);
        Assert.Null(last["note"]);
    }

    // Otherwise the next page would start at the same row, again and again.
    [Fact(Timeout = LimitMs)]
    public async Task A_row_too_long_for_the_text_still_comes_alone()
    {
        var page = Page(await CallAsync("list", """{"offset":7,"layerLength":5000}""", TestContext.Current.CancellationToken));

        Assert.Equal(1, page["returned"]!.GetValue<int>());
        Assert.Equal(8, page["nextOffset"]!.GetValue<int>());
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_batch_with_500_failures_lists_20_and_gives_the_counts()
    {
        var answer = await CallAsync("batch", "{}", TestContext.Current.CancellationToken);
        var summary = answer["structuredContent"]!;

        Assert.InRange(Encoding.UTF8.GetByteCount(Text(answer)), 1, Results.MaxTextBytes);
        Assert.Equal(
            (10_000, 9_400, 500, 100),
            (summary["total"]!.GetValue<int>(), summary["ok"]!.GetValue<int>(), summary["failed"]!.GetValue<int>(), summary["skipped"]!.GetValue<int>()));
        Assert.Equal(
            Enumerable.Range(0, 20).Select(i => i * 7),
            summary["failedItems"]!.AsArray().Select(item => item!["index"]!.GetValue<int>()));
        Assert.Equal("not_found", summary["failedItems"]![0]!["code"]!.GetValue<string>());
        Assert.Equal(Results.MaxRows, summary["created"]!.AsArray().Count);
        Assert.Equal(
            "Only 20 of the 500 failed items are listed. "
            + "Only 50 of the 9400 created objects are listed: find the others with query_entities.",
            summary["note"]!.GetValue<string>());
    }

    [Fact(Timeout = LimitMs)]
    public async Task Numbers_have_a_point_and_at_most_6_decimals()
    {
        var answer = await CallAsync("numbers", "{}", TestContext.Current.CancellationToken);

        Assert.Equal(
            """{"coordinate":1234.56789,"sum":0.3,"tiny":0,"large":9007199254740993,"count":3,"point":[1.5,-2.25,0]}""",
            Text(answer));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Text(answer)), answer["structuredContent"]));
    }

    [Fact]
    public void Warnings_are_added_to_a_result_whole()
    {
        var result = new CallToolResult
        {
            StructuredContent = JsonElement.Parse("""{"ok":1}"""),
            Content = [new TextContentBlock { Text = """{"ok":1}""" }],
        };

        Results.AddWarnings(result, [AuditWarning, LongWarning]);
        Results.AddWarnings(result, ["A third one."]);

        var text = ((TextContentBlock)Assert.Single(result.Content)).Text;
        Assert.Equal($$"""{"ok":1,"warnings":["{{AuditWarning}}","{{LongWarning}}","A third one."]}""", text);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(text), JsonNode.Parse(result.StructuredContent!.Value.GetRawText())));
    }

    [Fact]
    public void An_errors_warnings_are_whole_in_its_text_and_its_meta()
    {
        var result = ToolErrors.ToResult(ToolErrors.NameOf(ErrorCode.NotReady), "AutoCAD is not running.", null);

        Results.AddWarnings(result, [AuditWarning, LongWarning]);

        Assert.Null(result.StructuredContent);
        Assert.Equal(
            $"AutoCAD is not running. Only the user can fix this, so tell them. Warning: {AuditWarning} Warning: {LongWarning}",
            ((TextContentBlock)Assert.Single(result.Content)).Text);
        Assert.Equal(
            [AuditWarning, LongWarning],
            result.Meta![ToolErrors.MetaKey]!["warnings"]!.AsArray().Select(warning => warning!.GetValue<string>()));
    }

    private static JsonNode Page(JsonNode answer) => answer["structuredContent"]!;

    private static string Text(JsonNode answer) => answer["content"]![0]!["text"]!.GetValue<string>();

    private async Task<JsonNode> CallAsync(string tool, string arguments, CancellationToken token)
    {
        var answers = await ServerExchange.ExchangeAsync(
            folder,
            builder => builder.WithTools(
                [
                    ToolCatalogue.Tool(typeof(ResultTools), nameof(ResultTools.List)),
                    ToolCatalogue.Tool(typeof(ResultTools), nameof(ResultTools.Batch)),
                    ToolCatalogue.Tool(typeof(ResultTools), nameof(ResultTools.GetNumbers)),
                ]),
            [
                ServerExchange.Initialize,
                ServerExchange.Initialized,
                $$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""",
            ],
            token);
        var answer = answers[^1];
        Assert.Null(answer["isError"]);
        return answer;
    }

    private static class ResultTools
    {
        private const int Total = 10_000;

        // Like what the plugin gives: up to 200 rows from the offset on.
        [McpServerTool(Name = "list", UseStructuredContent = true)]
        public static Page<Row> List(int offset, int layerLength) =>
            Results.Page(
                [
                    .. Enumerable.Range(offset, Math.Min(200, Total - offset))
                        .Select(i => new Row($"{i:X}", "LINE", $"Murs extérieurs {new string('x', layerLength)}")),
                ],
                offset,
                Total);

        // 500 failed items, 100 skipped, and a created object for each of the others.
        [McpServerTool(Name = "batch", UseStructuredContent = true)]
        public static BatchSummary Batch()
        {
            var failed = Enumerable.Range(0, 500)
                .Select(i => new ItemError { Index = i * 7, Code = ErrorCode.NotFound, Message = $"No entity has the handle {i:X}." })
                .ToList();
            var failedIndexes = failed.Select(item => item.Index).ToHashSet();
            return Results.Summarize(new BatchResult
            {
                Total = Total,
                Ok = 9_400,
                Skipped = 100,
                Failed = failed,
                Created =
                [
                    .. Enumerable.Range(0, Total - 100).Where(i => !failedIndexes.Contains(i))
                        .Select(i => new CreatedObject { Index = i, Handle = $"{i + 100:X}" }),
                ],
            });
        }

        [McpServerTool(Name = "numbers", UseStructuredContent = true)]
        public static NumberSample GetNumbers() => new(1234.567890123, 0.1 + 0.2, -1e-9, 9_007_199_254_740_993, 3, [1.5, -2.25, 1e-7]);

        internal sealed record Row(string Handle, string Type, string Layer);

        internal sealed record NumberSample(double Coordinate, double Sum, double Tiny, long Large, int Count, IReadOnlyList<double> Point);
    }
}
