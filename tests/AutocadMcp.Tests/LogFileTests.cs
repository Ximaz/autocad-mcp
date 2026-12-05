using System.Globalization;
using AutocadMcp.Shared;
using Xunit;

namespace AutocadMcp.Tests;

public sealed class LogFileTests : IDisposable
{
    private const int ProcessId = 1234;

    private readonly string parent = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;

    // One hour ahead of UTC, so the local date is already the next day.
    private readonly Clock clock = new() { UtcNow = new DateTimeOffset(2026, 11, 30, 23, 5, 7, 89, TimeSpan.Zero) };

    private readonly string folder;
    private readonly LogFile log;

    public LogFileTests()
    {
        folder = Path.Combine(parent, "new", "logs");
        log = new LogFile("plugin", folder, ProcessId, clock);
    }

    public void Dispose() => TestFolder.Delete(parent);

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    [InlineData("th-TH")] // Its calendar is 543 years ahead.
    public void Entries_have_the_local_time_in_any_culture(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            log.Write("first");
            log.Write("second: é");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        Assert.Equal(["plugin-20261201-1234.log"], FileNames());
        Assert.Equal(
            ["2026-12-01 00:05:07.089 first", "2026-12-01 00:05:07.089 second: é"],
            ReadLines("plugin-20261201-1234.log"));
    }

    // PLG-06: so that a log can be pasted in a public issue.
    [Fact]
    public void Entries_hide_the_user_s_sid_and_folders()
    {
        var hiding = new LogFile(
            "plugin",
            folder,
            ProcessId,
            clock,
            new UserParts(("S-1-5-21-1-2-3-1001", "<user SID>"), (@"C:\Users\Jane", "%USERPROFILE%")));

        hiding.Write(@"Listening on autocad-mcp.s-1-5-21-1-2-3-1001.1234 for c:\users\jane\plan.dwg");

        Assert.Equal(
            [@"2026-12-01 00:05:07.089 Listening on autocad-mcp.<user SID>.1234 for %USERPROFILE%\plan.dwg"],
            ReadLines("plugin-20261201-1234.log"));
    }

    [Fact]
    public void CurrentPath_is_the_file_that_entries_go_to()
    {
        log.Write("entry");

        Assert.Equal(Path.Combine(folder, "plugin-20261201-1234.log"), log.CurrentPath);
        Assert.True(File.Exists(log.CurrentPath));
    }

    [Fact]
    public void Each_day_and_each_process_has_its_own_file()
    {
        log.Write("first day");
        new LogFile("plugin", folder, 5678, clock).Write("other process");
        clock.UtcNow += TimeSpan.FromDays(1);
        log.Write("second day");

        Assert.Equal(
            ["plugin-20261201-1234.log", "plugin-20261201-5678.log", "plugin-20261202-1234.log"], FileNames());
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    [InlineData("\u2028")]
    public void Only_the_first_line_of_an_entry_starts_with_a_date(string lineBreak)
    {
        log.Write($"error{lineBreak}2026-12-01 00:00:00.000 fake");

        Assert.Equal(
            ["2026-12-01 00:05:07.089 error", "    2026-12-01 00:00:00.000 fake"],
            ReadLines("plugin-20261201-1234.log"));
    }

    [Fact]
    public void Long_messages_are_cut()
    {
        var longest = new string('a', LogFile.MaxLength);
        log.Write(longest);
        log.Write(longest + "b");

        Assert.Equal(
            [$"2026-12-01 00:05:07.089 {longest}", $"2026-12-01 00:05:07.089 {longest} (cut)"],
            ReadLines("plugin-20261201-1234.log"));
    }

    [Fact]
    public void Several_threads_can_write_at_once()
    {
        Parallel.For(0, 400, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => log.Write($"entry {i}"));

        Assert.Equal(
            Enumerable.Range(0, 400).Select(i => $"2026-12-01 00:05:07.089 entry {i}").Order(StringComparer.Ordinal),
            ReadLines("plugin-20261201-1234.log").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Each_program_only_deletes_its_own_old_files()
    {
        Directory.CreateDirectory(folder);
        CreateFile("plugin-20261101-1.log", TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        CreateFile("plugin-20261101-2.log", TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        CreateFile("server-20261101.log", TimeSpan.FromDays(30));
        CreateFile("plugin-notes.txt", TimeSpan.FromDays(30));

        log.DeleteOldFiles();

        Assert.Equal(["plugin-20261101-2.log", "plugin-notes.txt", "server-20261101.log"], FileNames());

        new LogFile("server", folder, ProcessId, clock).DeleteOldFiles();

        Assert.Equal(["plugin-20261101-2.log", "plugin-notes.txt"], FileNames());

        void CreateFile(string name, TimeSpan age)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, "");
            File.SetLastWriteTimeUtc(path, (clock.UtcNow - age).UtcDateTime);
        }
    }

    [Fact]
    public void The_first_start_has_nothing_to_delete_and_logs_no_error()
    {
        log.DeleteOldFiles();

        Assert.Empty(FileNames());
    }

    [Fact]
    public void Errors_never_escape()
    {
        // A file where the folder should be.
        var blocked = Path.Combine(parent, "blocked");
        File.WriteAllText(blocked, "unchanged");
        var blockedLog = new LogFile("plugin", blocked, ProcessId, clock);

        blockedLog.Write("lost");
        blockedLog.DeleteOldFiles();

        Assert.Equal("unchanged", File.ReadAllText(blocked));
    }

    private string[] FileNames() =>
        [.. Directory.EnumerateFiles(folder).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    private string[] ReadLines(string fileName) => File.ReadAllLines(Path.Combine(folder, fileName));

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; }

        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(1), "test", "test");

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => UtcNow;

        public override long GetTimestamp() => UtcNow.UtcTicks;
    }
}
