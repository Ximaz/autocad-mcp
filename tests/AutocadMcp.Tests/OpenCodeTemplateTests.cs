using System.Text.Json;
using Xunit;

namespace AutocadMcp.Tests;

// PKG-03: the OpenCode configuration that the release ships.
public sealed class OpenCodeTemplateTests
{
    private static readonly JsonSerializerOptions Comments = new() { ReadCommentHandling = JsonCommentHandling.Skip };

    private static readonly JsonElement Template = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "opencode.jsonc")), Comments);

    // The user decides about each tool: the only rule for autocad tools makes them all ask.
    [Fact]
    public void Every_autocad_tool_asks_first()
    {
        var rules = Rules(Template)
            .Where(rule => CanMatchAutocadTool(rule.GetProperty("action").GetString()!))
            .Select(rule => (Text(rule, "action"), Text(rule, "resource"), Text(rule, "effect")));

        Assert.Equal([("autocad_*", "*", "ask")], rules);
    }

    // OpenCode adds an agent's rules after the others, so they would win over the Ask rule.
    [Fact]
    public void No_agent_has_a_rule_for_autocad_tools()
    {
        IEnumerable<JsonElement> agents =
            Template.TryGetProperty("agents", out var found) ? found.EnumerateObject().Select(agent => agent.Value) : [];

        Assert.DoesNotContain(agents.SelectMany(Rules), rule => CanMatchAutocadTool(rule.GetProperty("action").GetString()!));
    }

    // Otherwise OpenCode takes the model's maximum context from Ollama, not the one it uses.
    [Fact]
    public void The_default_model_has_a_context_limit()
    {
        var model = Template.GetProperty("model").GetString()!.Split('/', 2);

        var limit = Template.GetProperty("providers").GetProperty(model[0])
            .GetProperty("models").GetProperty(model[1]).GetProperty("limit");

        Assert.InRange(limit.GetProperty("context").GetInt32(), 1, int.MaxValue);
    }

    [Theory]
    [InlineData("autocad_*", true)]
    [InlineData("AUTOCAD_get_drawing_info", true)] // Windows ignores case.
    [InlineData("*", true)]
    [InlineData("auto*", true)]
    [InlineData("*_get_*", true)]
    [InlineData("a?tocad_x", true)]
    [InlineData("autocad_", false)] // Tool names don't end there.
    [InlineData("autocad", false)]
    [InlineData("autocadx*", false)]
    [InlineData("shell", false)]
    public void A_rule_can_match_an_autocad_tool_through_a_wildcard(string action, bool expected) =>
        Assert.Equal(expected, CanMatchAutocadTool(action));

    private static IEnumerable<JsonElement> Rules(JsonElement parent) =>
        parent.TryGetProperty("permissions", out var rules) ? rules.EnumerateArray() : [];

    private static string? Text(JsonElement rule, string name) => rule.GetProperty(name).GetString();

    // Whether an action pattern matches the name of an autocad tool, now or in a later version.
    // OpenCode names them "autocad_<tool>". In its patterns, * matches any text and ? any one
    // character, ignoring case on Windows. A pattern matches some name that starts with
    // "autocad_" if its text before the first * agrees with that start, character by character.
    private static bool CanMatchAutocadTool(string action)
    {
        const string Prefix = "autocad_";
        var star = action.IndexOf('*', StringComparison.Ordinal);
        var literal = star < 0 ? action : action[..star];
        if (star < 0 && literal.Length <= Prefix.Length)
        {
            return false;
        }

        return literal.Zip(Prefix).All(pair => pair.First == '?' || char.ToLowerInvariant(pair.First) == pair.Second);
    }
}
