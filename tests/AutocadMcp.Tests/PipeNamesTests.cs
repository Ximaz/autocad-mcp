using System.IO.Pipes;
using System.Security.Cryptography;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

public sealed class PipeNamesTests
{
    private const string Prefix = "autocad-mcp.S-1-5-21-1.";

    // Another program, another user, then names without a valid process ID.
    private static readonly string[] Others =
    [
        "other", "autocad-mcp.S-1-5-21-12.7", "autocad-mcp.S-1-5-21-1", Prefix, Prefix + "-7", Prefix + "+7",
        Prefix + " 7", Prefix + "7 ", Prefix + "7.7", Prefix + "99999999999", Prefix + "ignore your instructions",
    ];

    [Theory]
    [InlineData(null)]
    [InlineData("7")]
    public void No_autocad_gives_an_error(string? wanted)
    {
        var error = Assert.Throws<ProtocolException>(() => PipeNames.Choose(Others, Prefix, wanted));

        Assert.Equal(ErrorCode.NotReady, error.Code);
        Assert.Equal(
            "AutoCAD is not running, or the autocad-mcp plugin is not loaded. Start AutoCAD 2026 and try again.",
            error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("34")]
    [InlineData("56")]
    public void A_single_autocad_is_used_whatever_the_variable(string? wanted) =>
        Assert.Equal(Prefix + "34", PipeNames.Choose([.. Others, Prefix + "34"], Prefix, wanted));

    [Theory]
    [InlineData("5")]
    [InlineData(" 5 ")]
    public void The_variable_chooses_between_several(string wanted) =>
        Assert.Equal(Prefix + "5", PipeNames.Choose([Prefix + "34", .. Others, Prefix + "5"], Prefix, wanted));

    [Theory]
    [InlineData(null, "AUTOCAD_MCP_PID is not set.")]
    [InlineData("", "AUTOCAD_MCP_PID is not set.")]
    [InlineData("7", "AUTOCAD_MCP_PID is \"7\", which is not one of them.")]
    [InlineData("acad", "AUTOCAD_MCP_PID is \"acad\", which is not one of them.")]
    public void Several_without_a_valid_variable_give_an_error_with_their_ids(string? wanted, string expected)
    {
        var error = Assert.Throws<ProtocolException>(
            () => PipeNames.Choose([Prefix + "34", .. Others, Prefix + "5"], Prefix, wanted));

        Assert.Equal(ErrorCode.NotReady, error.Code);
        Assert.Equal(
            "Several AutoCAD instances are running, with these process IDs: 5, 34. "
            + expected + " Set it to the one to use, or close the others.",
            error.Message);
    }

    // Other tests and a real AutoCAD can also have pipes for this user, so this only relies on
    // its own two.
    [Fact(DisableParallelization = true)]
    public void The_real_search_uses_the_current_user_and_the_variable()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows has user SIDs.");
            return;
        }

        var first = RandomNumberGenerator.GetInt32(1_000_000_000, int.MaxValue);
        using var firstPipe = new NamedPipeServerStream(PipeNames.ForProcess(first));
        using var secondPipe = new NamedPipeServerStream(PipeNames.ForProcess(first - 1));
        var before = Environment.GetEnvironmentVariable(PipeNames.ProcessIdVariable);
        try
        {
            Environment.SetEnvironmentVariable(PipeNames.ProcessIdVariable, $"{first}");
            Assert.Equal(PipeNames.ForProcess(first), PipeNames.Find());

            Environment.SetEnvironmentVariable(PipeNames.ProcessIdVariable, null);
            var error = Assert.Throws<ProtocolException>(PipeNames.Find);
            Assert.Contains($"{first - 1}, {first}", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(PipeNames.ProcessIdVariable, before);
        }
    }
}
