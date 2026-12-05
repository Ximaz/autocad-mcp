using System.Text.Json;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

// TOOL-02. CI runs these tests in en-US and fr-FR: no text may depend on the culture.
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
}
