using System.Globalization;
using System.Text.Json;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using AutocadMcp.Shared;
using Xunit;

namespace AutocadMcp.Tests;

public sealed class StatusReportTests
{
    // One hour ahead of UTC.
    private readonly LogFileTests.Clock clock = new() { UtcNow = new DateTimeOffset(2026, 12, 4, 20, 5, 0, TimeSpan.Zero) };
    private readonly StatusReport report;

    public StatusReportTests() => report = new StatusReport(clock);

    [Fact]
    public async Task The_user_s_sid_and_folders_are_hidden_everywhere()
    {
        var hiding = new StatusReport(
            clock,
            new UserParts(
                ("S-1-5-21-1-2-3-1001", "<user SID>"),
                (@"C:\Users\Jane\AppData\Local", "%LOCALAPPDATA%"),
                (@"C:\Users\Jane", "%USERPROFILE%"),
                ("", "nothing to hide")));
        await hiding.WatchAsync(
            Request(1),
            Task.FromResult(Response.Failure(1, ErrorCode.HandlerFailed, @"IOException: C:\users\jane\Documents\plan.dwg")));

        var lines = hiding.Text(
            "0.1.0",
            "autocad-mcp.S-1-5-21-1-2-3-1001.1234",
            0,
            0,
            @"C:\Users\Jane\AppData\Local\autocad-mcp\logs\plugin-20261204-1234.log").Split('\n');

        Assert.Equal("Pipe: autocad-mcp.<user SID>.1234", lines[1]);
        Assert.Equal(
            @"  2026-12-04 21:05:00  request 1 (get_drawing_info): handler_failed: IOException: %USERPROFILE%\Documents\plan.dwg",
            lines[5]);
        Assert.Equal(@"Log file: %LOCALAPPDATA%\autocad-mcp\logs\plugin-20261204-1234.log", lines[6]);
    }

    [Fact]
    public void With_no_failure_the_report_says_so() =>
        Assert.Equal(
            """
            autocad-mcp plugin 0.1.0+abc, protocol 1
            Pipe: autocad-mcp-1234
            Connected servers: 1 (at most 4)
            Requests waiting or running: 2
            Last failed requests: none
            Log file: C:\logs\plugin.log
            """.ReplaceLineEndings("\n"),
            report.Text("0.1.0+abc", "autocad-mcp-1234", 1, 2, @"C:\logs\plugin.log"));

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    [InlineData("th-TH")] // Its calendar is 543 years ahead.
    public async Task The_last_five_failures_come_newest_first_in_any_culture(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        string text;
        try
        {
            for (var id = 1; id <= 7; id++)
            {
                clock.UtcNow += TimeSpan.FromSeconds(1);
                await report.WatchAsync(Request(id), Task.FromResult(Response.Failure(id, ErrorCode.NotReady, $"Error {id}.")));
            }

            text = report.Text("0.1.0", "pipe", 0, 0, "log");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        Assert.Equal(
            """
            autocad-mcp plugin 0.1.0, protocol 1
            Pipe: pipe
            Connected servers: 0 (at most 4)
            Requests waiting or running: 0
            Last failed requests, newest first:
              2026-12-04 21:05:07  request 7 (get_drawing_info): not_ready: Error 7.
              2026-12-04 21:05:06  request 6 (get_drawing_info): not_ready: Error 6.
              2026-12-04 21:05:05  request 5 (get_drawing_info): not_ready: Error 5.
              2026-12-04 21:05:04  request 4 (get_drawing_info): not_ready: Error 4.
              2026-12-04 21:05:03  request 3 (get_drawing_info): not_ready: Error 3.
            Log file: log
            """.ReplaceLineEndings("\n"),
            text);
    }

    [Fact]
    public async Task Only_errors_are_kept_each_on_one_short_line()
    {
        var success = new Response { Id = 1, Result = JsonSerializer.SerializeToElement(1) };
        var multiline = Response.Failure(2, ErrorCode.InvalidArguments, "first line\nsecond line");
        var tooLong = Response.Failure(3, ErrorCode.HandlerFailed, new string('a', StatusReport.MaxMessageLength + 1));

        Assert.Same(success, await report.WatchAsync(Request(1), Task.FromResult(success)));
        Assert.Same(multiline, await report.WatchAsync(Request(2), Task.FromResult(multiline)));
        await report.WatchAsync(Request(3), Task.FromResult(tooLong));

        var lines = report.Text("0.1.0", "pipe", 0, 0, "log").Split('\n');
        Assert.Equal(
            [
                $"  2026-12-04 21:05:00  request 3 (get_drawing_info): handler_failed: {new string('a', StatusReport.MaxMessageLength)} (cut)",
                "  2026-12-04 21:05:00  request 2 (get_drawing_info): invalid_arguments: first line second line",
            ],
            lines[5..7]);
        Assert.Equal("Log file: log", lines[7]);
    }

    private static Request Request(long id) =>
        new() { Id = id, Method = "get_drawing_info", Params = JsonSerializer.SerializeToElement(0), TimeoutMs = 1000 };
}
