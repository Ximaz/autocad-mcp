using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Protocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>
/// Shapes the tools' results for a small local model (SRV-06): its context is the real limit,
/// not AutoCAD. The text of a result is the compact JSON of its structuredContent, so clients
/// that drop structuredContent still give the model everything.
/// </summary>
internal static class Results
{
    /// <summary>The most bytes of text that a tool's result should have, without its warnings.</summary>
    public const int MaxTextBytes = 4 * 1024;

    /// <summary>The most rows in a page, and created objects in a batch's result.</summary>
    public const int MaxRows = 50;

    public const int MaxFailedItems = 20;

    /// <summary>
    /// Rounds the numbers of each successful result to 6 decimals, and writes its text again.
    /// </summary>
    /// <param name="next">Runs the tool.</param>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (request, cancellationToken) =>
    {
        var result = await next(request, cancellationToken);
        if (result.IsError != true && result.StructuredContent is { } content)
        {
            var node = JsonNode.Parse(content.GetRawText())!;
            Round(node);
            Write(result, node);
        }

        return result;
    };

    /// <summary>
    /// Adds warnings to a tool's result, even an error, without ever cutting them. An error has
    /// no structuredContent (SRV-10): its warnings go in its text, and in its _meta for programs.
    /// </summary>
    public static void AddWarnings(CallToolResult result, IReadOnlyList<string> warnings)
    {
        var error = result.IsError == true;
        var owner = error
            ? result.Meta![ToolErrors.MetaKey]!
            : JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;
        var list = owner["warnings"] as JsonArray ?? (JsonArray)(owner["warnings"] = new JsonArray())!;
        foreach (var warning in warnings)
        {
            list.Add(warning);
        }

        if (error)
        {
            var text = ((TextContentBlock)result.Content.Single()).Text;
            result.Content = [new TextContentBlock { Text = text + string.Concat(warnings.Select(warning => $" Warning: {warning}")) }];
        }
        else
        {
            Write(result, owner);
        }
    }

    /// <summary>Declares the warnings in a tool's output schema.</summary>
    public static JsonElement WithWarnings(JsonElement outputSchema)
    {
        var schema = JsonNode.Parse(outputSchema.GetRawText())!;
        var properties = schema["properties"] ??= new JsonObject();
        properties["warnings"] = new JsonObject
        {
            ["description"] = "Problems that didn't stop the tool. Tell the user about them.",
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string" },
        };
        return JsonElement.Parse(schema.ToJsonString());
    }

    /// <summary>One page of a list: as many rows as fit in the text, up to <see cref="MaxRows"/>.</summary>
    /// <param name="rows">The rows from <paramref name="offset"/> on. There can be more than fit.</param>
    /// <param name="offset">The first row's position in the whole list, from 0.</param>
    /// <param name="total">How many rows the whole list has.</param>
    public static Page<TRow> Page<TRow>(IReadOnlyList<TRow> rows, int offset, int total) =>
        Page(rows, offset, total, page => page);

    /// <summary>Like the other Page, for a result with more than the page: the rows fit in what is left.</summary>
    /// <param name="rows">Like in the other Page.</param>
    /// <param name="offset">Like in the other Page.</param>
    /// <param name="total">Like in the other Page.</param>
    /// <param name="wrap">Makes the result from the page.</param>
    public static TResult Page<TRow, TResult>(IReadOnlyList<TRow> rows, int offset, int total, Func<Page<TRow>, TResult> wrap) =>
        Fit(Math.Min(MaxRows, rows.Count), Math.Min(1, rows.Count), count =>
        {
            // At least one row, even if it is too long: the next page must start further on.
            var next = offset + count;
            return wrap(new Page<TRow>
            {
                Total = total,
                Returned = count,
                NextOffset = next < total ? next : null,
                Note = next < total
                    ? Invariant($"Rows {offset + 1} to {next} of {total}. To see more, call again with offset {next}.")
                    : null,
                Rows = [.. rows.Take(count)],
            });
        });

    /// <summary>
    /// A batch's result (PLG-04, SRV-05), with the counts, at most <see cref="MaxFailedItems"/>
    /// failed items and <see cref="MaxRows"/> created objects, as many as fit in the text.
    /// </summary>
    public static BatchSummary Summarize(BatchResult result)
    {
        var failed = Fit(Math.Min(MaxFailedItems, result.Failed.Count), 0, count => Make(count, 0)).FailedItems.Count;
        return Fit(Math.Min(MaxRows, result.Created.Count), 0, count => Make(failed, count));

        BatchSummary Make(int failedItems, int created)
        {
            List<string> notes = [];
            if (failedItems < result.Failed.Count)
            {
                notes.Add(Invariant($"Only {failedItems} of the {result.Failed.Count} failed items are listed."));
            }

            if (created < result.Created.Count)
            {
                notes.Add(Invariant(
                    $"Only {created} of the {result.Created.Count} created objects are listed: find the others with query_entities."));
            }

            return new BatchSummary
            {
                Total = result.Total,
                Ok = result.Ok,
                Failed = result.Failed.Count,
                Skipped = result.Skipped,
                Note = notes.Count > 0 ? string.Join(" ", notes) : null,
                FailedItems = [.. result.Failed.Take(failedItems)],
                Created = [.. result.Created.Take(created)],
            };
        }
    }

    /// <summary>
    /// The value made with the most items, from max down to min, whose text fits. The smaller
    /// one doesn't always fit when the larger one does: the last page has no note.
    /// </summary>
    public static T Fit<T>(int max, int min, Func<int, T> make)
    {
        for (var count = max; count > min; count--)
        {
            var value = make(count);
            if (JsonSerializer.SerializeToUtf8Bytes(value, ToolCatalogue.SerializerOptions).Length <= MaxTextBytes)
            {
                return value;
            }
        }

        return make(min);
    }

    private static void Round(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject properties:
                foreach (var (name, child) in properties.ToList())
                {
                    if (Rounded(child) is { } number)
                    {
                        properties[name] = number;
                    }
                    else
                    {
                        Round(child);
                    }
                }

                break;
            case JsonArray items:
                for (var i = 0; i < items.Count; i++)
                {
                    if (Rounded(items[i]) is { } number)
                    {
                        items[i] = number;
                    }
                    else
                    {
                        Round(items[i]);
                    }
                }

                break;
        }
    }

    // Only numbers with decimals or an exponent can be coordinates. Whole numbers stay as they
    // are, even those too large for a double. + 0.0 makes -0 into 0, which would be written "-0".
    private static JsonValue? Rounded(JsonNode? node) =>
        node is JsonValue value
        && value.GetValueKind() == JsonValueKind.Number
        && value.ToJsonString().AsSpan().IndexOfAny(".eE") >= 0
            ? JsonValue.Create(Math.Round(value.GetValue<double>(), 6) + 0.0)
            : null;

    private static void Write(CallToolResult result, JsonNode content)
    {
        result.StructuredContent = JsonElement.Parse(content.ToJsonString());
        result.Content = [new TextContentBlock { Text = content.ToJsonString(ToolCatalogue.SerializerOptions) }];
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One page of a list (SRV-06).</summary>
internal sealed record Page<TRow>
{
    public required int Total { get; init; }
    public required int Returned { get; init; }

    [Description("Where the next page starts. Absent on the last page.")]
    public int? NextOffset { get; init; }

    public string? Note { get; init; }
    public required IReadOnlyList<TRow> Rows { get; init; }
}

/// <summary>What a batch tool did with its items (SRV-06).</summary>
internal sealed record BatchSummary
{
    public required int Total { get; init; }

    [Description("Items whose changes are in the drawing.")]
    public required int Ok { get; init; }

    [Description("Items that changed nothing, because of an error.")]
    public required int Failed { get; init; }

    [Description("Items that weren't done, because the call stopped first.")]
    public required int Skipped { get; init; }

    public string? Note { get; init; }

    [Description("The first failed items, with their position in the call, from 0.")]
    public required IReadOnlyList<ItemError> FailedItems { get; init; }

    [Description("The first created objects, with the position of their item.")]
    public required IReadOnlyList<CreatedObject> Created { get; init; }
}
