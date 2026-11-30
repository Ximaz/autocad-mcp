using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace AutocadMcp.Plugin.Logic;

/// <summary>
/// Writes the plugin's log files. Several threads can use it at once, and it never throws.
/// Never log drawing content.
/// </summary>
/// <param name="folder">Created if needed. The server's logs are in the same one.</param>
/// <param name="processId">In the file names, so two AutoCAD instances never write to the same file.</param>
/// <param name="time">Gives the local date and time.</param>
internal sealed class PluginLog(string folder, int processId, TimeProvider time)
{
    /// <summary>Longer messages are cut: they can contain text from a client.</summary>
    public const int MaxLength = 10_000;

    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    private readonly object gate = new();

    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD, and there is nowhere else to report it.")]
    public void Write(string message)
    {
        try
        {
            // Only the first line of an entry starts with a date. So a client's text can't add a fake entry.
            var text = (message.Length > MaxLength ? message[..MaxLength] + " (cut)" : message)
                .ReplaceLineEndings(Environment.NewLine + "    ");
            lock (gate)
            {
                var now = time.GetLocalNow();
                Directory.CreateDirectory(folder);
                File.AppendAllText(
                    Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"plugin-{now:yyyyMMdd}-{processId}.log")),
                    string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-dd HH:mm:ss.fff} {text}{Environment.NewLine}"));
            }
        }
        catch (Exception)
        {
            // This line is lost.
        }
    }

    /// <summary>Deletes the plugin's log files that haven't changed for 7 days.</summary>
    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD. The next start tries again.")]
    public void DeleteOldFiles()
    {
        try
        {
            Directory.CreateDirectory(folder);
            var oldest = time.GetUtcNow().UtcDateTime - KeepFor;
            foreach (var file in Directory.EnumerateFiles(folder, "plugin-*.log"))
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
