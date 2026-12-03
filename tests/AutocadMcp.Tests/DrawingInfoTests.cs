using System.Text.Json;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

public class DrawingInfoTests
{
    /// <summary>
    /// The JSON is the same whatever the culture: CI runs these tests in en-US and fr-FR. On the
    /// pipe, accented letters and "+" are escaped.
    /// </summary>
    internal static readonly Dictionary<string, (DrawingInfo Info, string Json)> Samples = new()
    {
        ["saved"] = (
            new DrawingInfo
            {
                Name = "Façade.dwg",
                Path = @"C:\Plans\Façade.dwg",
                Modified = true,
                Insunits = 4,
                Units = "millimeters",
                Extents = new Extents { Min = [-1.5, 0, 0], Max = [1234.5678, 250.25, 0] },
                Entities = 3,
                EntityTypes = [new() { Type = "LINE", Count = 2 }, new() { Type = "CIRCLE", Count = 1 }],
                Layers = 2,
                Blocks = 1,
                Layouts = 2,
                CurrentLayer = "Murs extérieurs",
                OpenDrawings = [new() { Name = "Façade.dwg", Active = true }, new() { Name = "Drawing1.dwg", Active = false }],
                AutocadVersion = "25.1s (LMS Tech)",
                Locale = "FR",
                PluginVersion = "0.1.0+abc",
                ProtocolVersion = 1,
            },
            """{"name":"Fa\u00E7ade.dwg","path":"C:\\Plans\\Fa\u00E7ade.dwg","modified":true,"insunits":4,"units":"millimeters","extents":{"min":[-1.5,0,0],"max":[1234.5678,250.25,0]},"entities":3,"entityTypes":[{"type":"LINE","count":2},{"type":"CIRCLE","count":1}],"layers":2,"blocks":1,"layouts":2,"currentLayer":"Murs ext\u00E9rieurs","openDrawings":[{"name":"Fa\u00E7ade.dwg","active":true},{"name":"Drawing1.dwg","active":false}],"autocadVersion":"25.1s (LMS Tech)","locale":"FR","pluginVersion":"0.1.0\u002Babc","protocolVersion":1}"""),
        ["never saved and empty"] = (
            new DrawingInfo
            {
                Name = "Drawing1.dwg",
                Modified = false,
                Insunits = 0,
                Units = "unitless",
                Entities = 0,
                EntityTypes = [],
                Layers = 1,
                Blocks = 0,
                Layouts = 0,
                CurrentLayer = "0",
                OpenDrawings = [new() { Name = "Drawing1.dwg", Active = true }],
                AutocadVersion = "25.1s (LMS Tech)",
                Locale = "FR",
                PluginVersion = "0.1.0",
                ProtocolVersion = 1,
            },
            """{"name":"Drawing1.dwg","modified":false,"insunits":0,"units":"unitless","entities":0,"entityTypes":[],"layers":1,"blocks":0,"layouts":0,"currentLayer":"0","openDrawings":[{"name":"Drawing1.dwg","active":true}],"autocadVersion":"25.1s (LMS Tech)","locale":"FR","pluginVersion":"0.1.0","protocolVersion":1}"""),
    };

    public static TheoryData<string> SampleNames() => [.. Samples.Keys];

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void Writes_the_exact_json(string name) =>
        Assert.Equal(Samples[name].Json, JsonSerializer.Serialize(Samples[name].Info, ProtocolJsonContext.Default.DrawingInfo));

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void Reads_what_it_writes(string name)
    {
        var info = JsonSerializer.Deserialize(Samples[name].Json, ProtocolJsonContext.Default.DrawingInfo)!;

        Assert.Equal(Samples[name].Json, JsonSerializer.Serialize(info, ProtocolJsonContext.Default.DrawingInfo));
    }

    [Fact]
    public void NoParams_refuses_any_property()
    {
        Assert.NotNull(JsonSerializer.Deserialize("{}", ProtocolJsonContext.Default.NoParams));

        var error = Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize("""{"layer":"0"}""", ProtocolJsonContext.Default.NoParams));
        Assert.Contains("'layer'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "unitless")]
    [InlineData(4, "millimeters")]
    [InlineData(6, "meters")]
    [InlineData(24, "US survey miles")]
    [InlineData(25, "unknown")]
    [InlineData(-1, "unknown")]
    public void Units_have_their_AutoCAD_names(int code, string name) =>
        Assert.Equal(name, DrawingSummary.UnitsName(code));

    [Fact]
    public void The_most_common_types_come_first_then_by_name()
    {
        var (total, mostCommon) = DrawingSummary.CountTypes(["TEXT", "LINE", "CIRCLE", "LINE", "ARC", "ARC", "LINE"], 3);

        Assert.Equal(7, total);
        Assert.Equal(
            [("LINE", 3), ("ARC", 2), ("CIRCLE", 1)],
            mostCommon.Select(count => (count.Type, count.Count)));
    }

    [Fact]
    public void An_empty_model_space_has_no_types()
    {
        var (total, mostCommon) = DrawingSummary.CountTypes([], 10);

        Assert.Equal(0, total);
        Assert.Empty(mostCommon);
    }
}
