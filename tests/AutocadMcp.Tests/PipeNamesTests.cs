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
    [InlineData("")]
    [InlineData("34")]
    public void A_single_autocad_is_used(string? wanted) =>
        Assert.Equal(Prefix + "34", PipeNames.Choose([.. Others, Prefix + "34"], Prefix, wanted));

    [Theory]
    [InlineData("5", "5")]
    [InlineData("34", "34")]
    [InlineData(" 5 ", "5")]
    public void The_variable_chooses_between_several(string wanted, string expected) =>
        Assert.Equal(Prefix + expected, PipeNames.Choose([Prefix + "34", .. Others, Prefix + "5"], Prefix, wanted));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Several_without_the_variable_give_an_error_with_their_ids(string? wanted)
    {
        var error = Assert.Throws<ProtocolException>(
            () => PipeNames.Choose([Prefix + "34", .. Others, Prefix + "5"], Prefix, wanted));

        Assert.Equal(ErrorCode.NotReady, error.Code);
        Assert.Equal(
            "Several AutoCAD instances are running, with these process IDs: 5, 34. "
            + "Set AUTOCAD_MCP_PID to the one to use, or close the others.",
            error.Message);
    }

    [Theory]
    [InlineData("7", "34")]
    [InlineData("acad", "34")]
    [InlineData(" ", "34")]
    [InlineData("7", "5", "34")]
    [InlineData("acad", "5", "34")]
    public void Another_autocad_is_never_used_instead_of_the_variables(string wanted, params string[] running)
    {
        var error = Assert.Throws<ProtocolException>(
            () => PipeNames.Choose([.. running.Reverse().Select(id => Prefix + id), .. Others], Prefix, wanted));

        Assert.Equal(ErrorCode.NotReady, error.Code);
        Assert.Equal(
            $"AUTOCAD_MCP_PID is \"{wanted}\", but AutoCAD is running with these process IDs: "
            + $"{string.Join(", ", running)}. The ID changes each time AutoCAD starts. "
            + "Set the variable to the one to use, or remove it if only one is running.",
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
