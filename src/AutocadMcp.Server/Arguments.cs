using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>
/// Checks each call's arguments against its tool's input schema, before the tool runs. Model
/// output is untrusted, and the SDK doesn't check arguments: it only shows the schemas.
/// </summary>
internal static class Arguments
{
    /// <summary>For every array, even if its schema allows more.</summary>
    public const int MaxItems = 100_000;

    /// <summary>For every string, even if its schema allows more. Names have 255 in their schema.</summary>
    public const int MaxLength = 10_000;

    // Enough to fix the call, without filling the model's context.
    private const int MaxListed = 10;

    // The keywords that Check understands. The catalogue tests refuse the others, so that no
    // rule in a schema goes unchecked. M.E.AI 10.11 drops [Range]'s MinimumIsExclusive.
    private static readonly FrozenSet<string> Known = FrozenSet.Create(
        StringComparer.Ordinal,
        "type", "properties", "required", "additionalProperties", "items", "enum",
        "minimum", "maximum", "minLength", "maxLength", "minItems", "maxItems",
        "title", "description", "default");

    private static readonly JsonElement Anything = JsonElement.Parse("{}");

    /// <summary>Refuses invalid arguments with a <see cref="ToolException"/>.</summary>
    /// <param name="next">Runs the tool.</param>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => (request, cancellationToken) =>
        request.MatchedPrimitive is McpServerTool tool
            && Check(request.Params?.Arguments, tool.ProtocolTool.InputSchema) is { } problems
            ? throw new ToolException(ToolErrors.ValidationFailed, problems)
            : next(request, cancellationToken);

    /// <summary>Null if the arguments are valid, or else what is wrong with them.</summary>
    public static string? Check(IDictionary<string, JsonElement>? arguments, JsonElement schema)
    {
        var problems = new List<string>();
        CheckObject([.. arguments?.Select(a => (a.Key, a.Value)) ?? []], schema, "", problems);
        return problems.Count switch
        {
            0 => null,
            <= MaxListed => string.Join("; ", problems),
            _ => $"{string.Join("; ", problems.Take(MaxListed))}; and {problems.Count - MaxListed} more problems",
        };
    }

    /// <summary>The first keyword in the schema that <see cref="Check"/> doesn't understand, or null.</summary>
    public static string? UnknownKeyword(JsonElement schema)
    {
        var children = schema.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().Select(property => property.Value).ToList()
            : [];
        if (schema.TryGetProperty("items", out var items))
        {
            children.Add(items);
        }

        return schema.EnumerateObject().Select(keyword => keyword.Name).FirstOrDefault(name => !Known.Contains(name))
            ?? children.Select(UnknownKeyword).FirstOrDefault(name => name is not null);
    }

    private static void Check(JsonElement value, JsonElement schema, string path, List<string> problems)
    {
        if (schema.TryGetProperty("type", out var type))
        {
            string[] types = type.ValueKind == JsonValueKind.Array
                ? [.. type.EnumerateArray().Select(name => name.GetString()!)]
                : [type.GetString()!];
            if (!types.Any(name => Is(value, name)))
            {
                problems.Add($"{path}: must be {string.Join(" or ", types.Select(Describe))} (got {Show(value)})");
                return;
            }
        }

        if (schema.TryGetProperty("enum", out var values)
            && !values.EnumerateArray().Any(allowed => JsonElement.DeepEquals(allowed, value)))
        {
            problems.Add($"{path}: must be one of {string.Join(", ", values.EnumerateArray().Select(Show))} (got {Show(value)})");
            return;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                CheckObject([.. value.EnumerateObject().Select(p => (p.Name, p.Value))], schema, path, problems);
                break;
            case JsonValueKind.Array:
                if (InRange(value.GetArrayLength(), schema, "minItems", "maxItems", MaxItems, $"{path}: item count", problems))
                {
                    var items = schema.TryGetProperty("items", out var itemSchema) ? itemSchema : Anything;
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                    {
                        Check(item, items, $"{path}[{index++}]", problems);
                    }
                }

                break;
            case JsonValueKind.String:
                // In UTF-16 units, like AutoCAD: never more characters than the schema allows.
                InRange(value.GetString()!.Length, schema, "minLength", "maxLength", MaxLength, $"{path}: length", problems);
                break;
            case JsonValueKind.Number when !double.IsFinite(value.GetDouble()):
                // JSON numbers like 1e400 become infinite, with no error.
                problems.Add($"{path}: must be a finite number (got {Show(value)})");
                break;
            case JsonValueKind.Number:
                InRange(value.GetDouble(), schema, "minimum", "maximum", double.PositiveInfinity, $"{path}:", problems);
                break;
        }
    }

    private static void CheckObject(
        (string Name, JsonElement Value)[] members, JsonElement schema, string path, List<string> problems)
    {
        var properties = schema.TryGetProperty("properties", out var known) ? known : Anything;
        var closed = schema.TryGetProperty("additionalProperties", out var others) && others.ValueKind == JsonValueKind.False;
        foreach (var (name, value) in members)
        {
            if (properties.TryGetProperty(name, out var property))
            {
                Check(value, property, Join(path, name), problems);
            }
            else if (closed)
            {
                problems.Add($"{Join(path, Short(name))}: is not a known argument");
            }
            else
            {
                Check(value, Anything, Join(path, Short(name)), problems);
            }
        }

        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(name => name.GetString()!))
            {
                if (!members.Any(member => member.Name == name))
                {
                    problems.Add($"{Join(path, name)}: is required");
                }
            }
        }
    }

    // False if the value is out of range. The limit applies even if the schema allows more.
    private static bool InRange(
        double actual, JsonElement schema, string min, string max, double limit, string what, List<string> problems)
    {
        var low = schema.TryGetProperty(min, out var lowest) ? lowest.GetDouble() : double.NegativeInfinity;
        var high = Math.Min(schema.TryGetProperty(max, out var highest) ? highest.GetDouble() : limit, limit);

        // The server has no culture, but its tests do: 0.5 must not become 0,5.
        var problem = actual < low ? string.Create(CultureInfo.InvariantCulture, $"{what} must be at least {low} (got {actual})")
            : actual > high ? string.Create(CultureInfo.InvariantCulture, $"{what} must be at most {high} (got {actual})")
            : null;
        if (problem is not null)
        {
            problems.Add(problem);
        }

        return problem is null;
    }

    private static bool Is(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        // Not 2.0, which .NET can't read as an integer.
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => false,
    };

    private static string Describe(string type) => type switch
    {
        "integer" or "object" or "array" => "an " + type,
        "boolean" => "true or false",
        "null" => "null",
        _ => "a " + type,
    };

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    // The model's values and names can be huge.
    private static string Show(JsonElement value) => Short(value.GetRawText());

    private static string Short(string text) => text.Length <= 40 ? text : text[..40] + "...";
}
