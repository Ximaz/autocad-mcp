using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace AutocadMcp.Shared;

/// <summary>
/// Writes a program's log files. Several threads can use it at once, and it never throws.
/// Never log drawing content.
/// </summary>
/// <remarks>
/// Compiled into both the plugin and the server. It can't be in AutocadMcp.Protocol.dll: the
/// plugin also uses it to report that this DLL is missing.
/// </remarks>
/// <param name="program">"plugin" or "server": the start of the file names.</param>
/// <param name="folder">Created if needed. The plugin and the server can use the same one.</param>
/// <param name="processId">In the file names, so two processes never write to the same file.</param>
/// <param name="time">Gives the local date and time.</param>
/// <param name="hidden">Hidden in every entry. Without it, nothing is.</param>
internal sealed class LogFile(string program, string folder, int processId, TimeProvider time, UserParts? hidden = null)
{
    /// <summary>Longer messages are cut: they can contain text from a client.</summary>
    public const int MaxLength = 10_000;

    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    private readonly object gate = new();

    /// <summary>
    /// With DoNotVerify, because otherwise the path is empty if Windows' folder doesn't exist.
    /// The logs would then go to the current folder, like the user's project.
    /// </summary>
    public static string DefaultFolder => Path.Combine(
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "autocad-mcp",
        "logs");

    /// <summary>The file that <see cref="Write"/> uses now. Each day has its own.</summary>
    public string CurrentPath => PathFor(time.GetLocalNow());

    [SuppressMessage("Design", "CA1031", Justification = "A log must never stop the program, and there is nowhere else to report it.")]
    public void Write(string message)
    {
        try
        {
            message = hidden?.Hide(message) ?? message;

            // Only the first line of an entry starts with a date. So a client's text can't add a fake entry.
            var text = (message.Length > MaxLength ? message[..MaxLength] + " (cut)" : message)
                .ReplaceLineEndings(Environment.NewLine + "    ");
            lock (gate)
            {
                var now = time.GetLocalNow();
                Directory.CreateDirectory(folder);
                File.AppendAllText(
                    PathFor(now),
                    string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-dd HH:mm:ss.fff} {text}{Environment.NewLine}"));
            }
        }
        catch (Exception)
        {
            // This line is lost.
        }
    }

    private string PathFor(DateTimeOffset now) =>
        Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{program}-{now:yyyyMMdd}-{processId}.log"));

    /// <summary>Deletes the program's log files that haven't changed for 7 days.</summary>
    [SuppressMessage("Design", "CA1031", Justification = "A log must never stop the program. The next start tries again.")]
    public void DeleteOldFiles()
    {
        try
        {
            Directory.CreateDirectory(folder);
            var oldest = time.GetUtcNow().UtcDateTime - KeepFor;
            foreach (var file in Directory.EnumerateFiles(folder, program + "-*.log"))
            {
                if (File.GetLastWriteTimeUtc(file) < oldest)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception e)
        {
            Write($"Could not delete the old log files: {e.GetType().Name}: {e.Message}");
        }
    }
}
