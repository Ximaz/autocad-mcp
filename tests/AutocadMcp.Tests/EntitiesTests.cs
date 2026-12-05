using System.Text.Json;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

// TOOL-04 and TOOL-05. CI runs these tests in en-US and fr-FR: no text may depend on the culture.
public class EntitiesTests
{
    private static readonly EntityWindow Inside = new() { MinX = 0, MinY = 0, MaxX = 10, MaxY = 5 };
    private static readonly EntityWindow Crossing = Inside with { Crossing = true };

    [Theory]
    [InlineData(1, 1, 9, 4, true)]
    [InlineData(0, 0, 10, 5, true)]
    [InlineData(-1, 1, 9, 4, false)]
    [InlineData(1, -1, 9, 4, false)]
    [InlineData(1, 1, 9, 6, false)]
    [InlineData(11, 1, 12, 4, false)]
    public void An_inside_window_has_the_entities_fully_in_it_edges_included(double minX, double minY, double maxX, double maxY, bool expected) =>
        Assert.Equal(expected, EntityWindowTest.Contains(Inside, minX, minY, maxX, maxY));

    [Theory]
    [InlineData(1, 1, 9, 4, true)]
    [InlineData(-5, -5, 0, 0, true)]
    [InlineData(-1, 1, 9, 4, true)]
    [InlineData(-5, -5, 20, 20, true)]
    [InlineData(10.5, 1, 12, 4, false)]
    [InlineData(1, -3, 9, -0.5, false)]
    [InlineData(-3, 1, -0.5, 4, false)]
    [InlineData(1, 5.5, 9, 7, false)]
    public void A_crossing_window_also_has_the_entities_that_touch_it(double minX, double minY, double maxX, double maxY, bool expected) =>
        Assert.Equal(expected, EntityWindowTest.Contains(Crossing, minX, minY, maxX, maxY));

    [Fact]
    public void A_query_reads_back_what_it_writes()
    {
        const string Json = """{"types":["LINE","INSERT"],"layers":["Murs"],"block":"Porte","window":{"minX":-1.5,"minY":0,"maxX":10,"maxY":5,"crossing":true},"space":"Plan 1","offset":10,"limit":20}""";

        var query = JsonSerializer.Deserialize(Json, ProtocolJsonContext.Default.EntityQuery)!;

        Assert.Equal(-1.5, query.Window!.MinX);
        Assert.Equal(Json, JsonSerializer.Serialize(query, ProtocolJsonContext.Default.EntityQuery));
    }

    [Fact]
    public void Entity_lists_keep_the_names_of_types_and_layers_as_they_are()
    {
        var list = new EntityList
        {
            Total = 3,
            ByType = new Dictionary<string, int> { ["LINE"] = 2, ["INSERT"] = 1 },
            ByLayer = new Dictionary<string, int> { ["Murs extérieurs"] = 3 },
            Entities = [new EntityRow { Handle = "1F3", Type = "LINE", Layer = "Murs extérieurs" }],
        };

        var json = JsonSerializer.Serialize(list, ProtocolJsonContext.Default.EntityList);

        Assert.Equal(
            """{"total":3,"byType":{"LINE":2,"INSERT":1},"byLayer":{"Murs ext\u00E9rieurs":3},"entities":[{"handle":"1F3","type":"LINE","layer":"Murs ext\u00E9rieurs"}]}""",
            json);
    }

    [Theory]
    [InlineData("""{"offset":-1,"limit":1}""", "offset must be 0 or more (got -1).")]
    [InlineData("""{"offset":0,"limit":0}""", "limit must be from 1 to 50 (got 0).")]
    [InlineData("""{"offset":0,"limit":51}""", "limit must be from 1 to 50 (got 51).")]
    [InlineData("""{"offset":0,"limit":1,"window":{"minX":2,"minY":0,"maxX":1,"maxY":5}}""", "window: minX and minY must not be more than maxX and maxY.")]
    [InlineData("""{"offset":0,"limit":1,"window":{"minX":0,"minY":6,"maxX":1,"maxY":5}}""", "window: minX and minY must not be more than maxX and maxY.")]
    [InlineData("""{"offset":0,"limit":1,"window":{"minX":0,"minY":0,"maxX":1}}""", "maxY")]
    [InlineData("""{"offset":0,"limit":1,"window":{"minX":0,"minY":0,"maxX":1,"maxY":1,"mode":"inside"}}""", "mode")]
    [InlineData("""{"offset":0,"limit":1,"layer":"0"}""", "layer")]
    public void The_plugin_refuses_params_out_of_range_or_unknown(string json, string expected)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.EntityQuery));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "ByBlock")]
    [InlineData(256, "ByLayer")]
    public void An_entity_can_have_the_color_of_its_layer_or_block(int index, string expected) =>
        Assert.Equal(expected, LayerFormat.Color(index, 1, 2, 3));

    [Theory]
    [InlineData(-1, "ByLayer")]
    [InlineData(-2, "ByBlock")]
    [InlineData(-3, "Default")]
    [InlineData(0, "0")]
    [InlineData(25, "0.25")]
    [InlineData(211, "2.11")]
    public void Lineweights_are_millimeters_or_their_name(int code, string expected) =>
        Assert.Equal(expected, EntityFormat.Lineweight(code));

    [Fact]
    public void Angles_are_in_degrees() => Assert.Equal(90, EntityFormat.Degrees(Math.PI / 2), 9);

    [Fact]
    public void A_text_of_1000_characters_is_given_whole() =>
        Assert.Equal((new string('a', 1000), (int?)null), EntityFormat.Cut(new string('a', 1000)));

    [Fact]
    public void A_longer_text_is_cut_and_says_its_length() =>
        Assert.Equal((new string('a', 1000), (int?)1001), EntityFormat.Cut(new string('a', 1001)));

    // The emoji is two chars, the 1000th and the 1001st.
    [Fact]
    public void A_text_is_never_cut_in_the_middle_of_a_character() =>
        Assert.Equal((new string('a', 999), (int?)1002), EntityFormat.Cut(new string('a', 999) + "\uD83D\uDE00b"));

    [Fact]
    public void A_get_entities_request_has_1_to_50_handles()
    {
        static string Handles(int count) => $$"""{"handles":[{{string.Join(",", Enumerable.Repeat("\"1F3\"", count))}}]}""";

        Assert.Equal(50, JsonSerializer.Deserialize(Handles(50), ProtocolJsonContext.Default.EntityDetailsQuery)!.Handles.Count);
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(Handles(51), ProtocolJsonContext.Default.EntityDetailsQuery));
        Assert.Contains("handles must have 1 to 50 items (got 51).", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"handles":[]}""", "handles must have 1 to 50 items (got 0).")]
    [InlineData("""{"handles":["1F3","1F3X"]}""", "handles[1]: \"1F3X\" isn't a handle. A handle has 1 to 16 hexadecimal digits, like 1F3.")]
    [InlineData("""{"handles":["10000000000000000"]}""", "handles[0]: \"10000000000000000\" isn't a handle.")]
    [InlineData("""{}""", "handles")]
    [InlineData("""{"handles":["1F3"],"offset":0}""", "offset")]
    public void The_plugin_refuses_get_entities_params_that_are_wrong_or_unknown(string json, string expected)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.EntityDetailsQuery));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Entity_details_have_only_the_fields_given_and_errors_in_snake_case()
    {
        var list = new EntityDetailsList
        {
            Entities =
            [
                new EntityDetails { Handle = "dead", Error = ErrorCode.NotFound },
                new EntityDetails
                {
                    Handle = "1F3", Type = "INSERT", Layer = "Portes", Color = "ByLayer", Linetype = "ByBlock", Lineweight = "0.25",
                    Block = "Porte", Position = [1.5, 2, 0], Rotation = 90, Scale = [1, 1, 1],
                    Attributes = new Dictionary<string, string> { ["LARGEUR"] = "0,90" },
                },
            ],
        };

        Assert.Equal(
            """{"entities":[{"handle":"dead","error":"not_found"},{"handle":"1F3","type":"INSERT","layer":"Portes","color":"ByLayer","linetype":"ByBlock","lineweight":"0.25","position":[1.5,2,0],"rotation":90,"block":"Porte","scale":[1,1,1],"attributes":{"LARGEUR":"0,90"}}]}""",
            JsonSerializer.Serialize(list, ProtocolJsonContext.Default.EntityDetailsList));
    }
}
