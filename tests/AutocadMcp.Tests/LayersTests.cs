using System.Text.Json;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

// TOOL-02 and TOOL-03. CI runs these tests in en-US and fr-FR: no text may depend on the culture.
public class LayersTests
{
    [Theory]
    [InlineData(1, "red")]
    [InlineData(5, "blue")]
    [InlineData(7, "white")]
    [InlineData(8, "8")]
    [InlineData(255, "255")]
    public void Indexed_colors_have_AutoCADs_English_names_up_to_7_then_their_number(int index, string expected) =>
        Assert.Equal(expected, LayerFormat.Color(index, 1, 2, 3));

    [Fact]
    public void A_true_color_is_red_green_blue() => Assert.Equal("255,128,0", LayerFormat.Color(null, 255, 128, 0));

    [Theory]
    [InlineData(-3, null)]
    [InlineData(0, 0.0)]
    [InlineData(13, 0.13)]
    [InlineData(211, 2.11)]
    public void Lineweights_are_in_millimeters_and_Default_has_none(int code, double? expected) =>
        Assert.Equal(expected, LayerFormat.Lineweight(code));

    [Fact]
    public void A_layer_list_reads_back_what_it_writes()
    {
        var list = new LayerList
        {
            Total = 2,
            Layers =
            [
                new LayerInfo
                {
                    Name = "Murs extérieurs", On = true, Frozen = false, Locked = true, Color = "30", Linetype = "Continuous",
                    Lineweight = 0.25, Plottable = true, Current = true, Entities = 12,
                },
                new LayerInfo
                {
                    Name = "Defpoints", On = false, Frozen = true, Locked = false, Color = "white", Linetype = "Continuous",
                    Plottable = false, Current = false,
                },
            ],
        };

        var json = JsonSerializer.Serialize(list, ProtocolJsonContext.Default.LayerList);

        Assert.Equal(
            """{"total":2,"layers":[{"name":"Murs ext\u00E9rieurs","on":true,"frozen":false,"locked":true,"color":"30","linetype":"Continuous","lineweight":0.25,"plottable":true,"current":true,"entities":12},{"name":"Defpoints","on":false,"frozen":true,"locked":false,"color":"white","linetype":"Continuous","plottable":false,"current":false}]}""",
            json);
        var read = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.LayerList)!;
        Assert.Equal(list.Layers, read.Layers);
    }

    [Theory]
    [InlineData("""{"offset":-1,"limit":1,"withCounts":false}""", "offset must be 0 or more (got -1).")]
    [InlineData("""{"offset":0,"limit":0,"withCounts":false}""", "limit must be from 1 to 50 (got 0).")]
    [InlineData("""{"offset":0,"limit":51,"withCounts":false}""", "limit must be from 1 to 50 (got 51).")]
    [InlineData("""{"offset":0,"limit":1,"withCounts":false,"layer":"0"}""", "layer")]
    [InlineData("""{"offset":0,"limit":1}""", "withCounts")]
    public void The_plugin_refuses_params_out_of_range_or_unknown(string json, string expected)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.LayerListParams));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("red", (short)1)]
    [InlineData(" WHITE ", (short)7)]
    [InlineData("30", (short)30)]
    [InlineData("255", (short)255)]
    public void Indexed_colors_are_read_from_their_name_or_number(string text, short expected) =>
        Assert.Equal(((short?)expected, (byte)0, (byte)0, (byte)0), LayerFormat.ParseColor(text));

    [Theory]
    [InlineData("255,128,0")]
    [InlineData("255, 128, 0")]
    public void True_colors_are_read_from_red_green_blue(string text) =>
        Assert.Equal(((short?)null, (byte)255, (byte)128, (byte)0), LayerFormat.ParseColor(text));

    [Theory]
    [InlineData("0")]
    [InlineData("256")]
    [InlineData("-1")]
    [InlineData("256,0,0")]
    [InlineData("1,2")]
    [InlineData("pink")]
    [InlineData("")]
    public void Other_texts_are_not_colors(string text) => Assert.Null(LayerFormat.ParseColor(text));

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(0.05, 5)]
    [InlineData(0.25, 25)]
    [InlineData(1.06, 106)]
    [InlineData(2.11, 211)]
    [InlineData(0.251, null)]
    [InlineData(0.31, null)]
    [InlineData(2.12, null)]
    public void Only_AutoCADs_lineweights_are_accepted(double millimeters, int? expected) =>
        Assert.Equal(expected, LayerFormat.LineweightCode(millimeters));

    [Theory]
    [InlineData("""{"action":"create","name":"A","color":"red","linetype":"DASHED","lineweight":0.25,"on":false,"frozen":true,"locked":true,"plottable":false}""")]
    [InlineData("""{"action":"update","name":"A","newName":"B"}""")]
    [InlineData("""{"action":"update","name":"A","locked":false}""")]
    [InlineData("""{"action":"delete","name":"A"}""")]
    public void Items_that_make_sense_on_their_own_have_no_problem(string json) =>
        Assert.Null(LayerFormat.Problem(Change(json)));

    [Theory]
    [InlineData("""{"action":"create","name":"A","newName":"B"}""", "newName is only for update.")]
    [InlineData("""{"action":"delete","name":"A","newName":"B"}""", "newName is only for update.")]
    [InlineData("""{"action":"delete","name":"A","color":"red"}""", "delete takes only a name.")]
    [InlineData("""{"action":"delete","name":"A","linetype":"DASHED"}""", "delete takes only a name.")]
    [InlineData("""{"action":"delete","name":"A","lineweight":0.25}""", "delete takes only a name.")]
    [InlineData("""{"action":"delete","name":"A","on":true}""", "delete takes only a name.")]
    [InlineData("""{"action":"delete","name":"A","frozen":false}""", "delete takes only a name.")]
    [InlineData("""{"action":"delete","name":"A","locked":false}""", "delete takes only a name.")]
    [InlineData("""{"action":"delete","name":"A","plottable":true}""", "delete takes only a name.")]
    [InlineData("""{"action":"update","name":"A"}""", "update needs newName or a property to change.")]
    [InlineData("""{"action":"create","name":"A","color":"pink"}""", "color must be red, yellow, green, cyan, blue, magenta, white, a number from 1 to 255, or \"r,g,b\" (got \"pink\").")]
    [InlineData("""{"action":"update","name":"A","lineweight":0.3125}""", "lineweight must be one of 0, 0.05, 0.09, 0.13, 0.15, 0.18, 0.2, 0.25, 0.3, 0.35, 0.4, 0.5, 0.53, 0.6, 0.7, 0.8, 0.9, 1, 1.06, 1.2, 1.4, 1.58, 2, 2.11 (got 0.3125).")]
    public void Items_that_make_no_sense_say_why(string json, string expected) =>
        Assert.Equal(expected, LayerFormat.Problem(Change(json)));

    [Fact]
    public void Layer_changes_read_back_what_they_write()
    {
        const string Json = """{"items":[{"action":"create","name":"Murs","color":"1,2,3","lineweight":0.25,"frozen":false},{"action":"update","name":"Murs","newName":"Walls"},{"action":"delete","name":"Old"}]}""";

        var changes = JsonSerializer.Deserialize(Json, ProtocolJsonContext.Default.LayerChanges)!;

        Assert.Equal([LayerAction.Create, LayerAction.Update, LayerAction.Delete], changes.Items.Select(item => item.Action));
        Assert.Equal(Json, JsonSerializer.Serialize(changes, ProtocolJsonContext.Default.LayerChanges));
    }

    [Theory]
    [InlineData("""{"items":[{"action":"rename","name":"A"}]}""")]
    [InlineData("""{"items":[{"action":0,"name":"A"}]}""")]
    [InlineData("""{"items":[{"action":"create","name":"A","colour":"red"}]}""")]
    [InlineData("""{"items":[],"layer":"0"}""")]
    public void The_plugin_refuses_unknown_actions_and_fields(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.LayerChanges));

    private static LayerChange Change(string json) =>
        JsonSerializer.Deserialize($$"""{"items":[{{json}}]}""", ProtocolJsonContext.Default.LayerChanges)!.Items[0];
}
