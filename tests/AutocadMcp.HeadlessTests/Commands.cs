using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Autodesk.AutoCAD.Runtime;
using AutocadMcp.HeadlessTests;

[assembly: CommandClass(typeof(Commands))]

namespace AutocadMcp.HeadlessTests;

/// <summary>
/// The commands that run-tests.scr runs, in Core Console. Between the two, the script undoes the
/// last request with AutoCAD's own UNDO, and the second command checks what that did.
/// </summary>
/// <remarks>
/// Session: like the plugin's requests, which run in AutoCAD's Idle event, outside any command.
/// Each command writes all the results so far. Only the second one marks them finished, so
/// run-tests.cmd sees if the script stopped before it.
/// </remarks>
public static class Commands
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly List<TestResult> Results = [];
    private static Tests? tests;

    [CommandMethod("MCPTESTS", CommandFlags.Session)]
    public static void RunTests()
    {
        Run([new TestCase("The plugin's dispatcher starts, in Core Console's drawing", () => tests = new Tests(new Plugin()))], finished: false);
        Run(tests?.BeforeUndo ?? [], finished: false);
    }

    [CommandMethod("MCPTESTSUNDO", CommandFlags.Session)]
    public static void RunTestsAfterUndo() =>
        Run(tests?.AfterUndo ?? [new TestCase("MCPTESTS ran first", () => throw new TestFailure("MCPTESTS didn't run, or its tests didn't start."))], finished: true);

    [SuppressMessage("Design", "CA1031", Justification = "A failed test must not stop the others, or AutoCAD.")]
    private static void Run(IEnumerable<TestCase> cases, bool finished)
    {
        foreach (var test in cases)
        {
            var start = Stopwatch.GetTimestamp();
            string? failure = null;
            try
            {
                test.Run();
            }
            catch (System.Exception e)
            {
                failure = e is TestFailure ? e.Message : e.ToString();
            }

            Results.Add(new TestResult(
                test.Name, failure is null, failure, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        }

        // run-tests.cmd gives each language its own file.
        var path = Environment.GetEnvironmentVariable("AUTOCAD_MCP_TESTS_RESULTS")
            ?? Path.Combine(Path.GetTempPath(), "autocad-mcp-results.json");
        File.WriteAllText(path, JsonSerializer.Serialize(
            new { Finished = finished, Results, Log = tests?.Plugin.Log ?? [] }, Indented));
    }
}

/// <summary>One check. It fails if it throws.</summary>
internal sealed record TestCase(string Name, Action Run);

internal sealed record TestResult(string Name, bool Passed, string? Message, long DurationMs);

/// <summary>A check that failed: its message is enough, without a stack trace.</summary>
[SuppressMessage("Design", "CA1032", Justification = "Only made with a message.")]
[SuppressMessage("Design", "CA1064", Justification = "Only these tests throw and catch it.")]
internal sealed class TestFailure(string message) : System.Exception(message);
