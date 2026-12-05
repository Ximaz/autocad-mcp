#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

// PKG-02: the release's install.cmd and uninstall.cmd, run like a user would, by an administrator
// (GitHub's Windows runner is one): a refusal while AutoCAD runs, an install, an upgrade, then the
// uninstall. It changes this computer, so it stops if autocad-mcp is already installed. On
// Windows, from the repository's root:
//     dotnet run build/InstallRun.cs -- <folder with autocad-mcp-installer.zip>
// PublishAot=false and no lock file, like Package.cs.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

const string Installer = "autocad-mcp-installer";

if (args.Length != 1 || !File.Exists("AutocadMcp.slnx") || !OperatingSystem.IsWindows())
{
    await Console.Error.WriteLineAsync("On Windows, as an administrator, from the repository's root: dotnet run build/InstallRun.cs -- <folder with autocad-mcp-installer.zip>");
    return 2;
}

var release = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0]));

// Next to the release folder, not inside it: CI uploads that folder.
var work = release + "-install-run";
try
{
    await RunAsync(Path.Combine(release, $"{Installer}.zip"), work);
    return 0;
}
catch (InvalidOperationException e)
{
    await Console.Error.WriteLineAsync(e.Message);
    return 1;
}
catch (OperationCanceledException)
{
    await Console.Error.WriteLineAsync("A script didn't finish within 1 minute.");
    return 1;
}
finally
{
    try
    {
        Directory.Delete(work, recursive: true);
    }
    catch (IOException)
    {
        // Already gone, or still in use after a failure. The error above says why.
    }
}

[SupportedOSPlatform("windows")]
static async Task RunAsync(string zip, string work)
{
    var installed = Path.Combine(
        Environment.GetEnvironmentVariable("ProgramW6432")!, "Autodesk", "ApplicationPlugins", "AutocadMcp.bundle");
    Check(!Directory.Exists(installed), $"autocad-mcp is already installed in {installed}, and this check would remove it.");
    Check(File.Exists(zip), $"There is no {zip}.");
    var expected = BundleFiles(zip);

    // Refused while AutoCAD runs: here, a copy of ping.exe called acad.exe. Nothing changes.
    var installer = Extract(zip, Path.Combine(work, "first"));
    var acad = Path.Combine(work, "acad.exe");
    File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), acad);
    using (var autocad = Process.Start(new ProcessStartInfo(acad, ["-n", "120", "127.0.0.1"]) { RedirectStandardOutput = true })!)
    {
        try
        {
            var refused = await RunScriptAsync(Path.Combine(installer, "install.cmd"));
            Check(
                refused.Contains("Close AutoCAD first", StringComparison.Ordinal) && !Directory.Exists(installed) && Directory.Exists(installer),
                "install.cmd should refuse while AutoCAD runs, and change nothing.");
        }
        finally
        {
            autocad.Kill();
            await autocad.WaitForExitAsync();
        }
    }

    await RunScriptAsync(Path.Combine(installer, "install.cmd"));
    CheckInstalled(installed, expected, installer);

    // An upgrade replaces the whole folder: a file that the new version doesn't have goes.
    await File.WriteAllTextAsync(Path.Combine(installed, "old.txt"), "old");
    installer = Extract(zip, Path.Combine(work, "second"));
    await RunScriptAsync(Path.Combine(installer, "install.cmd"));
    CheckInstalled(installed, expected, installer);

    var uninstalled = await RunScriptAsync(Path.Combine(installed, "uninstall.cmd"));
    Check(
        uninstalled.Contains("autocad-mcp is uninstalled", StringComparison.Ordinal) && !Directory.Exists(installed),
        $"uninstall.cmd should remove {installed}.");
    await Console.Out.WriteLineAsync("install.cmd refused while AutoCAD ran, installed, upgraded and removed its own folder. uninstall.cmd removed the plugin.");
}

// The bundle's files, as paths inside it.
static List<string> BundleFiles(string zip)
{
    const string Prefix = $"{Installer}/AutocadMcp.bundle/";
    using var archive = ZipFile.OpenRead(zip);
    return [.. archive.Entries.Select(entry => entry.FullName)
        .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal))
        .Select(name => name[Prefix.Length..])
        .Order(StringComparer.Ordinal)];
}

// Like a downloaded zip, each file gets Windows' "downloaded from the internet" mark.
static string Extract(string zip, string folder)
{
    ZipFile.ExtractToDirectory(zip, folder);
    foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
    {
        File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
    }

    return Path.Combine(folder, Installer);
}

[SupportedOSPlatform("windows")]
static void CheckInstalled(string installed, List<string> expected, string installer)
{
    var files = Directory.GetFiles(installed, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(installed, file).Replace('\\', '/'))
        .Order(StringComparer.Ordinal)
        .ToList();
    Check(files.SequenceEqual(expected), $"{installed} has: {string.Join(", ", files)}");

    var marked = files.Where(file => File.Exists(Path.Combine(installed, file) + ":Zone.Identifier")).ToList();
    Check(marked.Count == 0, $"These files still have the downloaded-file mark: {string.Join(", ", marked)}");

    // Like everything in Program Files: only administrators can change the files.
    const FileSystemRights Changes = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    SecurityIdentifier[] everybody =
    [
        new(WellKnownSidType.BuiltinUsersSid, null),
        new(WellKnownSidType.AuthenticatedUserSid, null),
        new(WellKnownSidType.WorldSid, null),
    ];
    foreach (var file in files)
    {
        var rules = new FileInfo(Path.Combine(installed, file)).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            Check(
                rule.AccessControlType != AccessControlType.Allow
                    || !everybody.Contains(rule.IdentityReference)
                    || (rule.FileSystemRights & Changes) == 0,
                $"Users who aren't administrators can change {file}.");
        }
    }

    Check(!Directory.Exists(installer), $"install.cmd should remove {installer}.");
}

// With no input, as when the script is double-clicked and the user presses a key at each pause.
static async Task<string> RunScriptAsync(string script)
{
    var start = new ProcessStartInfo("cmd.exe", ["/c", script])
    {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = Environment.SystemDirectory,
    };
    using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
    using var cmd = Process.Start(start)!;
    cmd.StandardInput.Close();
    var output = cmd.StandardOutput.ReadToEndAsync(limit.Token);
    var errors = cmd.StandardError.ReadToEndAsync(limit.Token);
    await cmd.WaitForExitAsync(limit.Token);
    var text = await output + await errors;
    await Console.Out.WriteLineAsync($"> {script}{Environment.NewLine}{text}");
    return text;
}

static void Check([DoesNotReturnIf(false)] bool ok, string message)
{
    if (!ok)
    {
        throw new InvalidOperationException(message);
    }
}
