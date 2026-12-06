using System.Text.Json;
using System.Text.Json.Nodes;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

// TOOL-04 to TOOL-08. CI runs these tests in en-US and fr-FR: no text may depend on the culture.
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
    [InlineData("""{"offset":0,"limit":1,"types":["LINE",null]}""", "types and layers can't have null names.")]
    [InlineData("""{"offset":0,"limit":1,"layers":[null]}""", "types and layers can't have null names.")]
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

    [Theory]
    [InlineData("""{"type":"LINE","start":[0,0],"end":[10,5,2]}""", null)]
    [InlineData("""{"type":"ARC","center":[0,0],"radius":5,"startAngle":0,"endAngle":90}""", null)]
    [InlineData("""{"type":"LWPOLYLINE","vertices":[[0,0,1],[10,0,1],[10,5,1]],"bulges":[0,0.5,0],"closed":true}""", null)]
    [InlineData("""{"type":"LWPOLYLINE","vertices":[[0,0],[10,0,0]]}""", null)]
    [InlineData("""{"type":"TEXT","content":"A","position":[0,0],"layer":"Murs","color":"red","linetype":"ByLayer"}""", null)]
    [InlineData("""{"type":"MTEXT","content":"Line 1\nLine 2","position":[0,0],"height":2.5,"rotation":90}""", null)]
    [InlineData("""{"type":"INSERT","block":"Porte","position":[0,0],"scale":[1,-1,1],"attributes":[{"tag":"LARGEUR","value":""}]}""", null)]
    [InlineData("""{"type":"LINE","start":[0,0]}""", "LINE needs start, end.")]
    [InlineData("""{"type":"ARC","center":[0,0],"radius":5}""", "ARC needs center, radius, startAngle, endAngle.")]
    [InlineData("""{"type":"INSERT","position":[0,0]}""", "INSERT needs block, position.")]
    [InlineData("""{"type":"LINE","start":[0,0],"end":[1,1],"radius":2}""", "LINE has no radius.")]
    [InlineData("""{"type":"CIRCLE","center":[0,0],"radius":1,"rotation":0}""", "CIRCLE has no rotation.")]
    [InlineData("""{"type":"CIRCLE","center":[0,0],"radius":-1}""", "radius must be more than 0.")]
    [InlineData("""{"type":"CIRCLE","center":[0,0],"radius":0}""", "radius must be more than 0.")]
    [InlineData("""{"type":"LINE","start":[0],"end":[1,1]}""", "start must be [x, y] or [x, y, z].")]
    [InlineData("""{"type":"TEXT","content":"A","position":[0,0,0,0]}""", "position must be [x, y] or [x, y, z].")]
    [InlineData("""{"type":"LWPOLYLINE","vertices":[[0,0]]}""", "vertices must have 2 points or more.")]
    [InlineData("""{"type":"LWPOLYLINE","vertices":[[0,0],[1]]}""", "vertices[1] must be [x, y] or [x, y, z].")]
    [InlineData("""{"type":"LWPOLYLINE","vertices":[[0,0,0],[1,0,1]]}""", "every vertex must have the same z: a LWPOLYLINE is flat.")]
    [InlineData("""{"type":"LWPOLYLINE","vertices":[[0,0],[1,0]],"bulges":[0]}""", "bulges must have one number per vertex.")]
    [InlineData("""{"type":"TEXT","content":"","position":[0,0]}""", "content can't be empty.")]
    [InlineData("""{"type":"MTEXT","content":" \n ","position":[0,0]}""", "content can't be empty.")]
    [InlineData("""{"type":"TEXT","content":"a\nb","position":[0,0]}""", "TEXT has one line: use MTEXT for several.")]
    [InlineData("""{"type":"TEXT","content":"a","position":[0,0],"height":0}""", "height must be more than 0.")]
    [InlineData("""{"type":"INSERT","block":"Porte","position":[0,0],"scale":[1,0,1]}""", "scale must be [x, y, z], without 0.")]
    [InlineData("""{"type":"INSERT","block":"Porte","position":[0,0],"scale":[2,2]}""", "scale must be [x, y, z], without 0.")]
    public void An_item_to_create_has_the_fields_of_its_type_and_valid_values(string json, string? expected) =>
        Assert.Equal(expected, JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.NewEntity)!.Problem());

    [Theory]
    [InlineData("""{"type":"SPLINE"}""", "$.type")]
    [InlineData("""{"type":1}""", "$.type")]
    [InlineData("""{"type":"LINE","start":[0,0],"end":[1,1],"width":1}""", "width")]
    [InlineData("""{"start":[0,0],"end":[1,1]}""", "type")]
    [InlineData("""{"type":"INSERT","block":"A","position":[0,0],"attributes":[{"tag":"A"}]}""", "value")]
    public void The_plugin_refuses_items_with_an_unknown_type_or_field(string json, string expected)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.NewEntity));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_creation_request_reads_back_what_it_writes()
    {
        const string Json = """{"items":[{"type":"LWPOLYLINE","layer":"Murs","vertices":[[0,0],[1.5,0]],"closed":true},{"type":"INSERT","position":[0,0],"block":"Porte","attributes":[{"tag":"N","value":"1"}]}],"space":"Plan 1","createMissingLayers":true}""";

        var creation = JsonSerializer.Deserialize(Json, ProtocolJsonContext.Default.EntityCreation)!;

        Assert.Equal(EntityType.Lwpolyline, creation.Items[0].Type);
        Assert.Equal(Json, JsonSerializer.Serialize(creation, ProtocolJsonContext.Default.EntityCreation));
    }

    [Theory]
    [InlineData("ByLayer", (short)256)]
    [InlineData(" BYBLOCK ", (short)0)]
    [InlineData("red", (short)1)]
    [InlineData("30", (short)30)]
    public void An_entitys_color_can_also_be_ByLayer_or_ByBlock(string text, short expected) =>
        Assert.Equal(((short?)expected, (byte)0, (byte)0, (byte)0), EntityFormat.ParseColor(text));

    [Theory]
    [InlineData("0")]
    [InlineData("256")]
    [InlineData("By Layer")]
    public void Other_texts_arent_entity_colors(string text) => Assert.Null(EntityFormat.ParseColor(text));

    [Fact]
    public void A_true_color_stays_red_green_blue() =>
        Assert.Equal(((short?)null, (byte)255, (byte)128, (byte)0), EntityFormat.ParseColor("255,128,0"));

    [Fact]
    public void Angles_are_given_in_degrees_and_set_in_radians() => Assert.Equal(Math.PI, EntityFormat.Radians(180), 12);

    [Fact]
    public void MText_contents_keep_backslashes_and_braces_and_start_a_paragraph_at_each_line_break() =>
        Assert.Equal(
            """C:\\Temp \{1\}\P2\P3\P4""",
            EntityFormat.MTextContents("""C:\Temp {1}""" + "\r\n2\n3\r4"));

    [Theory]
    [InlineData("""{"handle":"2CE","layer":"Murs"}""", null)]
    [InlineData("""{"handle":"2ce","color":"red","linetype":"ByLayer","lineweight":"0.25"}""", null)]
    [InlineData("""{"handle":"2CE","move":[1,2]}""", null)]
    [InlineData("""{"handle":"2CE","rotate":{"center":[0,0,0],"angle":-90},"content":"A"}""", null)]
    [InlineData("""{"handle":"2CE","scale":{"center":[0,0],"factor":0.5},"attributes":[{"tag":"N","value":""}]}""", null)]
    [InlineData("""{"handle":"2CE"}""", "Nothing to change: give layer, color, linetype, lineweight, move, rotate, scale, content or attributes.")]
    [InlineData("""{"handle":"2CX","layer":"0"}""", "\"2CX\" isn't a handle. A handle has 1 to 16 hexadecimal digits, like 1F3.")]
    [InlineData("""{"handle":"","layer":"0"}""", "\"\" isn't a handle. A handle has 1 to 16 hexadecimal digits, like 1F3.")]
    [InlineData("""{"handle":"2CE","move":[1,2],"scale":{"center":[0,0],"factor":2}}""", "Give move, rotate and scale in separate items: they are done in the items' order.")]
    [InlineData("""{"handle":"2CE","move":[1]}""", "move must be [x, y] or [x, y, z].")]
    [InlineData("""{"handle":"2CE","rotate":{"center":[0],"angle":90}}""", "rotate.center must be [x, y] or [x, y, z].")]
    [InlineData("""{"handle":"2CE","scale":{"center":[0,0,0,0],"factor":2}}""", "scale.center must be [x, y] or [x, y, z].")]
    [InlineData("""{"handle":"2CE","scale":{"center":[0,0],"factor":0}}""", "scale.factor must be more than 0.")]
    [InlineData("""{"handle":"2CE","scale":{"center":[0,0],"factor":-1}}""", "scale.factor must be more than 0.")]
    [InlineData("""{"handle":"2CE","content":" "}""", "content can't be empty.")]
    public void An_item_to_change_has_a_handle_and_valid_changes_with_one_transform_at_most(string json, string? expected) =>
        Assert.Equal(expected, JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.EntityChange)!.Problem());

    [Theory]
    [InlineData("""{"layer":"0"}""", "handle")]
    [InlineData("""{"handle":"2CE","width":1}""", "width")]
    [InlineData("""{"handle":"2CE","rotate":{"center":[0,0]}}""", "angle")]
    [InlineData("""{"handle":"2CE","rotate":{"center":[0,0],"angle":90,"axis":[0,0,1]}}""", "axis")]
    [InlineData("""{"handle":"2CE","lineweight":0.25}""", "$.lineweight")]
    public void The_plugin_refuses_changes_with_an_unknown_or_missing_field(string json, string expected)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.EntityChange));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_modification_request_reads_back_what_it_writes()
    {
        const string Json = """{"items":[{"handle":"2CE","lineweight":"ByLayer","rotate":{"center":[1,2],"angle":45.5}},{"handle":"2CF","scale":{"center":[0,0],"factor":2},"attributes":[{"tag":"N","value":"1"}]}]}""";

        var changes = JsonSerializer.Deserialize(Json, ProtocolJsonContext.Default.EntityChanges)!;

        Assert.Equal(45.5, changes.Items[0].Rotate!.Angle);
        Assert.Equal(Json, JsonSerializer.Serialize(changes, ProtocolJsonContext.Default.EntityChanges));
    }

    [Theory]
    [InlineData("ByLayer", -1)]
    [InlineData(" byblock ", -2)]
    [InlineData("DEFAULT", -3)]
    [InlineData("0", 0)]
    [InlineData("0.25", 25)]
    [InlineData(" 2.11 ", 211)]
    [InlineData("2.5e-1", 25)]
    public void An_entitys_lineweight_is_its_name_or_millimeters_like_get_entities_gives_it(string text, int expected) =>
        Assert.Equal(expected, EntityFormat.LineweightCode(text));

    [Theory]
    [InlineData("0.26")]
    [InlineData("-0.25")]
    [InlineData("0,25")]
    [InlineData("3")]
    [InlineData("By Layer")]
    [InlineData("NaN")]
    [InlineData("")]
    public void Other_texts_arent_lineweights(string text) => Assert.Null(EntityFormat.LineweightCode(text));

    [Fact]
    public void A_wrong_lineweight_lists_the_right_ones_in_millimeters_with_a_dot() =>
        Assert.Equal(
            "lineweight must be ByLayer, ByBlock, Default, or one of 0, 0.05, 0.09, 0.13, 0.15, 0.18, 0.2, 0.25, 0.3, 0.35, 0.4, 0.5, 0.53, 0.6, 0.7, 0.8, 0.9, 1, 1.06, 1.2, 1.4, 1.58, 2, 2.11 (got \"0,25\").",
            EntityFormat.WrongLineweight("0,25"));

    [Fact]
    public void A_match_request_has_the_filters_of_query_entities_and_reads_back_what_it_writes()
    {
        const string Json = """{"expectedCount":12,"types":["CIRCLE"],"layers":["TEMP"],"block":"Porte","window":{"minX":0,"minY":0,"maxX":10,"maxY":5,"crossing":true},"space":"Plan 1"}""";

        var match = JsonSerializer.Deserialize(Json, ProtocolJsonContext.Default.EntityMatch)!;

        Assert.Equal(12, match.ExpectedCount);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Json), JsonNode.Parse(JsonSerializer.Serialize(match, ProtocolJsonContext.Default.EntityMatch))));
    }

    [Theory]
    [InlineData("""{"expectedCount":1,"window":{"minX":10,"minY":0,"maxX":0,"maxY":5}}""", "window: minX and minY must not be more than maxX and maxY.")]
    [InlineData("""{"expectedCount":1,"layers":[null]}""", "types and layers can't have null names.")]
    [InlineData("""{"expectedCount":1,"offset":0}""", "offset")]
    [InlineData("""{"types":["LINE"]}""", "expectedCount")]
    public void The_plugin_refuses_match_params_that_are_wrong_or_unknown(string json, string expected)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.EntityMatch));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_wrong_count_says_only_the_count_that_was_expected() =>
        Assert.Equal(
            "The filters don't match exactly 12 entities, so nothing was deleted. Run query_entities with the same filters to see what they match.",
            EntityMatch.Mismatch(12));

    [Fact]
    public void A_deletion_request_reads_back_what_it_writes()
    {
        const string Json = """{"handles":["2CE","1F3"]}""";

        Assert.Equal(Json, JsonSerializer.Serialize(JsonSerializer.Deserialize(Json, ProtocolJsonContext.Default.EntityDeletion)!, ProtocolJsonContext.Default.EntityDeletion));
    }
}
