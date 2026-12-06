using System.Text.Json;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

// TOOL-09. CI runs these tests in en-US and fr-FR: no text may depend on the culture.
public class BlocksTests
{
    [Fact]
    public void A_block_list_reads_back_what_it_writes()
    {
        var list = new BlockList
        {
            Total = 2,
            Blocks =
            [
                new BlockInfo
                {
                    Name = "Fenêtre",
                    Entities = 12,
                    BasePoint = [1.5, 0, 0],
                    Attributes = [new BlockAttributeInfo { Tag = "LARGEUR", Prompt = "Largeur ?", Default = "90" }, new BlockAttributeInfo { Tag = "REF" }],
                    References = 3,
                },
                new BlockInfo { Name = "Porte", Entities = 4, BasePoint = [0, 0, 0] },
            ],
        };

        var json = JsonSerializer.Serialize(list, ProtocolJsonContext.Default.BlockList);

        const string Expected = """{"total":2,"blocks":[{"name":"Fen\u00EAtre","entities":12,"basePoint":[1.5,0,0],"attributes":[{"tag":"LARGEUR","prompt":"Largeur ?","default":"90"},{"tag":"REF"}],"references":3},{"name":"Porte","entities":4,"basePoint":[0,0,0]}]}""";
        Assert.Equal(Expected, json);
        Assert.Equal(Expected, JsonSerializer.Serialize(JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.BlockList)!, ProtocolJsonContext.Default.BlockList));
    }

    [Fact]
    public void A_list_request_reads_back_what_it_writes()
    {
        const string Json = """{"offset":10,"limit":20,"includeAnonymous":true,"withReferenceCounts":false}""";

        Assert.Equal(Json, JsonSerializer.Serialize(JsonSerializer.Deserialize(Json, ProtocolJsonContext.Default.BlockListParams)!, ProtocolJsonContext.Default.BlockListParams));
    }

    [Theory]
    [InlineData("""{"offset":-1,"limit":1,"includeAnonymous":false,"withReferenceCounts":false}""", "offset must be 0 or more (got -1).")]
    [InlineData("""{"offset":0,"limit":0,"includeAnonymous":false,"withReferenceCounts":false}""", "limit must be from 1 to 50 (got 0).")]
    [InlineData("""{"offset":0,"limit":51,"includeAnonymous":false,"withReferenceCounts":false}""", "limit must be from 1 to 50 (got 51).")]
    [InlineData("""{"offset":0,"limit":1,"includeAnonymous":false,"withReferenceCounts":false,"withCounts":true}""", "withCounts")]
    [InlineData("""{"offset":0,"limit":1,"includeAnonymous":false}""", "withReferenceCounts")]
    public void The_plugin_refuses_params_out_of_range_or_unknown(string json, string expected)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.BlockListParams));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }
}
