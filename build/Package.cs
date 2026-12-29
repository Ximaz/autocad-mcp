#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

// Makes the release zip (CI-02). From the repository's root:
//     dotnet run build/Package.cs -- <output folder> [version]
// A release (CI-03) gives the version from its tag; it replaces the one in Directory.Build.props.
// The folder gets autocad-mcp.zip, the only release file (PKG-02), and autocad-mcp-tests.zip, the
// headless tests for the test computer (TST-07), which is never released. The zip has one folder,
// autocad-mcp, with install.cmd, THIRD-PARTY-NOTICES.txt, SHA256SUMS and the bundle. The server
// exe and the OpenCode template (PKG-03) are only in the bundle. The script checks what it makes,
// so a wrong bundle, or a dependency that AutoCAD would load (TST-05), fails CI.
// PublishAot=false: otherwise this script's own restore would need packages for the current
// platform. It uses no package, so it needs no lock file.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

const string Server = "AutocadMcp.Server.exe";
const string Notices = "THIRD-PARTY-NOTICES.txt";
const string Bundle = "AutocadMcp.bundle";
const string Sums = "SHA256SUMS";

// The zip's name, and its one folder: extracting it never spreads files where it is.
const string Root = "autocad-mcp";

// The bundle's layout, from PKG-01 (#36), with the notices of the exe that it contains. install.cmd
// copies it whole, so it also has the uninstaller (PKG-02) and the OpenCode template (PKG-03).
string[] layout =
[
    "PackageContents.xml",
    Notices,
    "uninstall.cmd",
    "opencode.jsonc",
    "Contents/Windows/AutocadMcp.Plugin.dll",
    "Contents/Windows/AutocadMcp.Protocol.dll",
    "Contents/Server/AutocadMcp.Server.exe",
];

// Inside the exe, but not in the lock file. The exe's launcher (singlefilehost.exe) comes from
// Microsoft.NETCore.App.Host.win-x64, which isn't listed: on Windows, the SDK can take it from its
// own folder, which has no licence data. Both packs come from the same .NET source, with the
// same licence and notices (checked for 10.0.15).
const string RuntimePack = "Microsoft.NETCore.App.Runtime.win-x64";

if (args.Length is not (1 or 2) || !File.Exists("AutocadMcp.slnx"))
{
    Console.Error.WriteLine("From the repository's root: dotnet run build/Package.cs -- <output folder> [version]");
    return 2;
}

var output = Directory.CreateDirectory(args[0]).FullName;
var work = Directory.CreateTempSubdirectory("autocad-mcp-package-").FullName;
try
{
    Check(!Directory.EnumerateFileSystemEntries(output).Any(), $"The output folder must be empty: {output}");
    Package();
    return 0;
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
finally
{
    Directory.Delete(work, recursive: true);
}

void Package()
{
    var version = args.Length == 2 ? args[1] : Dotnet("msbuild", "src/AutocadMcp.Plugin", "-getProperty:Version").Trim();
    Check(Regex.IsMatch(version, @"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$"), $"Not a version (x.y.z or x.y.z-suffix): {version}");
    var published = Path.Combine(work, "server");
    var plugin = Path.Combine(work, "plugin");

    // The publish settings are in the server's project file.
    Dotnet("publish", "src/AutocadMcp.Server", "-c", "Release", "-o", published, $"-p:Version={version}");
    Dotnet("build", "src/AutocadMcp.Plugin", "-c", "Release", "-o", plugin, $"-p:Version={version}");

    // One version everywhere (CI-03), as Windows shows it in each file's properties. Only builds
    // made on Windows write it into the exe: releases are made there.
    var versioned = new List<string> { Path.Combine(plugin, "AutocadMcp.Plugin.dll"), Path.Combine(plugin, "AutocadMcp.Protocol.dll") };
    if (OperatingSystem.IsWindows())
    {
        versioned.Add(Path.Combine(published, Server));
    }

    foreach (var file in versioned)
    {
        var product = FileVersionInfo.GetVersionInfo(file).ProductVersion?.Split('+')[0];
        Check(product == version, $"{Path.GetFileName(file)} has the version \"{product}\", but the version is {version}.");
    }

    // Anything else would be a dependency that isn't inside the exe.
    var files = Directory.GetFiles(published).Select(Path.GetFileName).ToList();
    Check(files is [Server], $"The server's publish folder must only have {Server}, but has: {string.Join(", ", files)}");

    // Constraint 2 (#1, TST-05): AutoCAD loads our two DLLs and nothing else of ours. They may use
    // .NET 8's own assemblies: those that MSBuild took from its reference pack, so a NuGet package
    // that replaces one of them isn't among them.
    var dlls = Directory.GetFiles(plugin, "*.dll", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
    Check(dlls is ["AutocadMcp.Plugin.dll", "AutocadMcp.Protocol.dll"], $"The plugin's build folder must only have its own DLLs, but has: {string.Join(", ", dlls)}");
    using var references = JsonDocument.Parse(Dotnet("msbuild", "src/AutocadMcp.Plugin", "-p:Configuration=Release", "-t:ResolveReferences", "-getItem:ReferencePath"));
    var dotnet = references.RootElement.GetProperty("Items").GetProperty("ReferencePath").EnumerateArray()
        .Where(item => item.TryGetProperty("FrameworkReferenceName", out var framework) && framework.GetString() == "Microsoft.NETCore.App")
        .Select(item => item.GetProperty("Filename").GetString()!)
        .ToList();
    CheckReferences(Path.Combine(plugin, "AutocadMcp.Plugin.dll"), [.. dotnet, "AcDbMgd", "AcCoreMgd", "AutocadMcp.Protocol"]);
    CheckReferences(Path.Combine(plugin, "AutocadMcp.Protocol.dll"), dotnet);

    var notices = Path.Combine(work, Notices);
    File.WriteAllText(notices, NoticesText());

    // cmd misreads some scripts with Unix line endings. .gitattributes gives them Windows ones.
    foreach (var script in new[] { "build/install.cmd", "build/uninstall.cmd" })
    {
        Check(!Regex.IsMatch(File.ReadAllText(script), "(?<!\r)\n"), $"{script} must have Windows line endings (CRLF).");
    }

    // Where each file comes from, by its path in the zip's folder. The check below compares the
    // zip with the layout.
    var release = new Dictionary<string, string>
    {
        ["install.cmd"] = "build/install.cmd",
        [Notices] = notices,
        [$"{Bundle}/PackageContents.xml"] = Path.Combine(plugin, "PackageContents.xml"),
        [$"{Bundle}/{Notices}"] = notices,
        [$"{Bundle}/uninstall.cmd"] = "build/uninstall.cmd",
        [$"{Bundle}/opencode.jsonc"] = "build/opencode.jsonc",
        [$"{Bundle}/Contents/Windows/AutocadMcp.Plugin.dll"] = Path.Combine(plugin, "AutocadMcp.Plugin.dll"),
        [$"{Bundle}/Contents/Windows/AutocadMcp.Protocol.dll"] = Path.Combine(plugin, "AutocadMcp.Protocol.dll"),
        [$"{Bundle}/Contents/Server/AutocadMcp.Server.exe"] = Path.Combine(published, Server),
    };

    // Every other file, in the format of sha256sum -c.
    var sums = new StringBuilder();
    foreach (var (entry, file) in release.OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
        using var stream = File.OpenRead(file);
        sums.Append(Convert.ToHexStringLower(SHA256.HashData(stream))).Append("  ").Append(entry).Append('\n');
    }

    release[Sums] = Path.Combine(work, Sums);
    File.WriteAllText(release[Sums], sums.ToString());

    var zipPath = Path.Combine(output, $"{Root}.zip");
    using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
    {
        foreach (var (entry, file) in release)
        {
            zip.CreateEntryFromFile(file, $"{Root}/{entry}", CompressionLevel.Optimal);
        }
    }

    CheckRelease(zipPath, version);
    PackageTests(version, plugin, dotnet);
    Console.Write(sums);
}

// The headless tests' kit (TST-07), with the release's own plugin DLLs: the tests run what ships.
// run-tests.cmd copies the DLLs where run-tests.scr loads them.
void PackageTests(string version, string plugin, List<string> dotnet)
{
    var built = Path.Combine(work, "tests");
    Dotnet("build", "tests/AutocadMcp.HeadlessTests", "-c", "Release", "-o", built, $"-p:Version={version}");
    var tests = Path.Combine(built, "AutocadMcp.HeadlessTests.dll");
    CheckReferences(tests, [.. dotnet, "AcDbMgd", "AcCoreMgd", "AutocadMcp.Plugin", "AutocadMcp.Protocol"]);

    var kit = new Dictionary<string, string>
    {
        ["AutocadMcp.HeadlessTests.dll"] = tests,
        ["AutocadMcp.Plugin.dll"] = Path.Combine(plugin, "AutocadMcp.Plugin.dll"),
        ["AutocadMcp.Protocol.dll"] = Path.Combine(plugin, "AutocadMcp.Protocol.dll"),
        ["run-tests.cmd"] = "tests/AutocadMcp.HeadlessTests/run-tests.cmd",
        ["run-tests.scr"] = "tests/AutocadMcp.HeadlessTests/run-tests.scr",
    };
    foreach (var script in kit.Values.Where(file => file.StartsWith("tests/", StringComparison.Ordinal)))
    {
        Check(!Regex.IsMatch(File.ReadAllText(script), "(?<!\r)\n"), $"{script} must have Windows line endings (CRLF).");
    }

    using var zip = ZipFile.Open(Path.Combine(output, $"{Root}-tests.zip"), ZipArchiveMode.Create);
    foreach (var (entry, file) in kit)
    {
        zip.CreateEntryFromFile(file, $"{Root}-tests/{entry}", CompressionLevel.Optimal);
    }
}

// What PKG-01 (#36) asks of the bundle, and SHA256SUMS, read from the zip that is shipped.
void CheckRelease(string zipPath, string version)
{
    using var zip = ZipFile.OpenRead(zipPath);
    var entries = zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToList();
    var expected = layout.Select(entry => $"{Root}/{Bundle}/{entry}")
        .Append($"{Root}/install.cmd")
        .Append($"{Root}/{Notices}")
        .Append($"{Root}/{Sums}")
        .Order(StringComparer.Ordinal)
        .ToList();
    Check(entries.SequenceEqual(expected), $"The zip has: {string.Join(", ", entries)}");

    using (var reader = new StreamReader(zip.GetEntry($"{Root}/{Sums}")!.Open()))
    {
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split("  ", 2)).ToList();
        var listed = lines.Select(line => $"{Root}/{line[1]}").Order(StringComparer.Ordinal);
        Check(listed.SequenceEqual(entries.Where(entry => entry != $"{Root}/{Sums}")), $"{Sums} doesn't list every other file once.");
        foreach (var line in lines)
        {
            using var file = zip.GetEntry($"{Root}/{line[1]}")!.Open();
            Check(Convert.ToHexStringLower(SHA256.HashData(file)) == line[0], $"{Sums} has the wrong hash for {line[1]}.");
        }
    }

    using var stream = zip.GetEntry($"{Root}/{Bundle}/PackageContents.xml")!.Open();
    var package = XDocument.Load(stream).Root!;
    var appVersion = package.Attribute("AppVersion")?.Value;
    Check(appVersion == version, $"PackageContents.xml has AppVersion {appVersion}, but the version is {version}.");
    foreach (var module in package.Descendants().Select(element => element.Attribute("ModuleName")?.Value).OfType<string>())
    {
        Check(entries.Contains($"{Root}/{Bundle}/{module.TrimStart('.', '/')}"), $"PackageContents.xml refers to {module}, which isn't in the bundle.");
    }
}

// Constraints 2 and 4 (#1, TST-05): no AcMgd, and nothing else that isn't allowed.
static void CheckReferences(string dll, IReadOnlyCollection<string> allowed)
{
    using var pe = new PEReader(File.OpenRead(dll));
    var metadata = pe.GetMetadataReader();
    var others = metadata.AssemblyReferences
        .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
        .Where(name => !allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
        .ToList();
    Check(others.Count == 0, $"{Path.GetFileName(dll)} references {string.Join(", ", others)}, which isn't allowed inside AutoCAD (constraints 2 and 4 in #1).");
}

// Each package in the server's lock file, and the runtime packs: licence, copyright, project,
// then the text of each licence, and each package's own third-party notices. Everything is in
// the file, because the computers that use the server can be offline.
string NoticesText()
{
    using var assets = JsonDocument.Parse(File.ReadAllText("src/AutocadMcp.Server/obj/project.assets.json"));
    var packagesFolder = assets.RootElement.GetProperty("packageFolders").EnumerateObject().First().Name;
    var downloads = assets.RootElement.GetProperty("project").GetProperty("frameworks").EnumerateObject().Single().Value
        .GetProperty("downloadDependencies").EnumerateArray()
        .ToDictionary(pack => pack.GetProperty("name").GetString()!, pack => pack.GetProperty("version").GetString()!.Trim('[', ']').Split(',')[0]);

    using var lockFile = JsonDocument.Parse(File.ReadAllText("src/AutocadMcp.Server/packages.lock.json"));
    var packages = lockFile.RootElement.GetProperty("dependencies").EnumerateObject()
        .SelectMany(target => target.Value.EnumerateObject())
        .Where(package => package.Value.TryGetProperty("resolved", out _))
        .Select(package => (Id: package.Name, Version: package.Value.GetProperty("resolved").GetString()!))
        .Append((Id: RuntimePack, Version: downloads.GetValueOrDefault(RuntimePack) ?? throw new InvalidOperationException($"{RuntimePack} wasn't restored.")))
        .Distinct()
        .OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase);

    var list = new StringBuilder();
    var licences = new SortedSet<string>(StringComparer.Ordinal);
    var notices = new List<string>();
    foreach (var (id, packageVersion) in packages)
    {
        var folder = Path.Combine(packagesFolder, Lower(id), Lower(packageVersion));
        var metadata = XDocument.Load(Path.Combine(folder, $"{Lower(id)}.nuspec")).Root!.Elements().First(element => element.Name.LocalName == "metadata");
        var licence = metadata.Elements().FirstOrDefault(element => element.Name.LocalName == "license" && element.Attribute("type")?.Value == "expression")?.Value;
        Check(
            licence is not null && File.Exists($"build/licenses/{licence}.txt"),
            $"{id} {packageVersion} has the licence \"{licence ?? "(not an expression)"}\". If it may be shipped, add its text as build/licenses/<licence>.txt.");
        licences.Add(licence!);

        list.Append('\n').Append(id).Append(' ').Append(packageVersion).Append('\n')
            .Append("  Licence: ").Append(licence).Append(" (text below)\n")
            .Append("  Copyright: ").Append(Value(metadata, "copyright") ?? "(not given)").Append('\n')
            .Append("  Project: ").Append(Value(metadata, "projectUrl") ?? "(not given)").Append('\n');

        var noticeFile = Directory.GetFiles(folder).FirstOrDefault(file => Path.GetFileName(file).Equals("THIRD-PARTY-NOTICES.TXT", StringComparison.OrdinalIgnoreCase));
        if (noticeFile is not null)
        {
            var notice = File.ReadAllText(noticeFile).ReplaceLineEndings("\n").Trim();
            if (!notices.Contains(notice))
            {
                notices.Add(notice);
            }

            list.Append("  Third-party notices: notices ").Append(notices.IndexOf(notice) + 1).Append(" below\n");
        }
    }

    var text = new StringBuilder("autocad-mcp uses the third-party software below: the packages in the server's lock file, and the .NET runtime inside AutocadMcp.Server.exe. The exe's launcher comes from Microsoft.NETCore.App.Host.win-x64, part of the same .NET release as the runtime, with the same licence and notices.\n\n== Packages ==\n").Append(list);
    foreach (var licence in licences)
    {
        text.Append("\n== Licence: ").Append(licence).Append(" ==\n\n").Append(File.ReadAllText($"build/licenses/{licence}.txt").ReplaceLineEndings("\n").Trim()).Append('\n');
    }

    foreach (var (notice, index) in notices.Select((notice, index) => (notice, index)))
    {
        text.Append("\n== Notices ").Append(index + 1).Append(" ==\n\n").Append(notice).Append('\n');
    }

    return text.ToString();
}

string Dotnet(params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo("dotnet", arguments) { RedirectStandardOutput = true })!;
    var text = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    Check(process.ExitCode == 0, $"dotnet {string.Join(' ', arguments)} failed:\n{text}");
    return text;
}

static string? Value(XElement metadata, string name) =>
    metadata.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value;

[SuppressMessage("Globalization", "CA1308", Justification = "NuGet's folder and file names are lowercase.")]
static string Lower(string text) => text.ToLowerInvariant();

static void Check([DoesNotReturnIf(false)] bool ok, string message)
{
    if (!ok)
    {
        throw new InvalidOperationException(message);
    }
}
