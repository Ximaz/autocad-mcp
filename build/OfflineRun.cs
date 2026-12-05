#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

// Layer 3 (TST-06): the server exe from the release's bundle runs in a bare Windows container
// (Nano Server), with no network and no .NET installed. It must answer a short MCP exchange, then
// stop when its input closes. On Windows with Docker, from the repository's root:
//     dotnet run build/OfflineRun.cs -- <folder with autocad-mcp-installer.zip>
// PublishAot=false and no lock file, like Package.cs.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Text.Json;

const string Meta = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"offline-run","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}""";

if (args.Length != 1 || !File.Exists("AutocadMcp.slnx"))
{
    await Console.Error.WriteLineAsync("From the repository's root: dotnet run build/OfflineRun.cs -- <folder with autocad-mcp-installer.zip>");
    return 2;
}

// Next to the release folder, so the container can read it like that folder: it can't read the
// temporary folder, which is in the user's profile. But not inside it: CI uploads that folder.
var release = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0]));
var folder = Directory.CreateDirectory(release + "-offline-run").FullName;
try
{
    ExtractServer(Path.Combine(release, "autocad-mcp-installer.zip"), folder);
    await RunAsync(folder);
    return 0;
}
catch (InvalidOperationException e)
{
    await Console.Error.WriteLineAsync(e.Message);
    return 1;
}
catch (IOException e)
{
    // For example, if the exe can't start without an installed .NET.
    await Console.Error.WriteLineAsync($"The server stopped early: {e.Message}");
    return 1;
}
catch (OperationCanceledException)
{
    await Console.Error.WriteLineAsync("The server didn't answer or stop within 1 minute.");
    return 1;
}
finally
{
    try
    {
        Directory.Delete(folder, recursive: true);
    }
    catch (IOException)
    {
        // The exe is still in use if the server didn't stop. The error above says why.
    }
}

// The exe that users run: the one inside the bundle.
static void ExtractServer(string installer, string folder)
{
    Check(File.Exists(installer), $"There is no {installer}.");
    using var zip = ZipFile.OpenRead(installer);
    var entry = zip.GetEntry("autocad-mcp-installer/AutocadMcp.bundle/Contents/Server/AutocadMcp.Server.exe");
    Check(entry is not null, $"{installer} has no AutocadMcp.bundle/Contents/Server/AutocadMcp.Server.exe.");
    entry.ExtractToFile(Path.Combine(folder, "AutocadMcp.Server.exe"), overwrite: true);
}

static async Task RunAsync(string release)
{
    // Without a VM ("process" isolation), the container's Windows must be the host's version.
    var tag = Environment.OSVersion.Version.Build switch
    {
        20348 => "ltsc2022",
        26100 => "ltsc2025",
        var build => throw new InvalidOperationException($"No Nano Server image is known for Windows build {build}: add its tag here."),
    };
    var image = $"mcr.microsoft.com/windows/nanoserver:{tag}";
    using (var pull = Process.Start("docker", ["pull", "--quiet", image]))
    {
        await pull.WaitForExitAsync();
        Check(pull.ExitCode == 0, $"docker pull {image} failed.");
    }

    var docker = new ProcessStartInfo(
        "docker",
        ["run", "--rm", "--interactive", "--isolation=process", "--network=none", $"--volume={release}:C:\\release:ro", image, @"C:\release\AutocadMcp.Server.exe"])
    {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
    };
    using var server = Process.Start(docker)!;
    using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));

    await AskAsync(server, 1, """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":""" + Meta + "}}", limit.Token);
    var listed = await AskAsync(server, 2, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{"_meta":""" + Meta + "}}", limit.Token);
    var called = await AskAsync(server, 3, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_drawing_info","arguments":{},"_meta":""" + Meta + "}}", limit.Token);

    var names = listed.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToList();
    var snapshot = JsonElement.Parse(await File.ReadAllTextAsync("tests/snapshots/tools-list.json", limit.Token));
    var expected = snapshot.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToList();
    Check(names.SequenceEqual(expected), $"The server lists {string.Join(", ", names)}, but the snapshot has {string.Join(", ", expected)}.");

    var text = called.GetProperty("content")[0].GetProperty("text").GetString() ?? "";
    Check(
        called.TryGetProperty("isError", out var isError) && isError.GetBoolean() && text.StartsWith("AutoCAD is not running", StringComparison.Ordinal),
        $"get_drawing_info should say that AutoCAD is not running, but answered: {called}");

    var time = Stopwatch.StartNew();
    server.StandardInput.Close();
    while (await server.StandardOutput.ReadLineAsync(limit.Token) is { } line)
    {
        Parse(line);
    }

    await server.WaitForExitAsync(limit.Token);
    Check(server.ExitCode == 0, $"The server stopped with exit code {server.ExitCode}.");
    await Console.Out.WriteLineAsync($"The server answered with no network and no .NET installed, and stopped {time.ElapsedMilliseconds} ms after its input closed (container included).");
}

static async Task<JsonElement> AskAsync(Process server, int id, string message, CancellationToken cancellationToken)
{
    await server.StandardInput.WriteLineAsync(message.AsMemory(), cancellationToken);
    await server.StandardInput.FlushAsync(cancellationToken);
    while (await server.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
    {
        var answer = Parse(line);
        if (answer.TryGetProperty("id", out var answered) && answered.GetInt32() == id)
        {
            Check(answer.TryGetProperty("result", out var result), $"Request {id} failed: {line}");
            return result;
        }
    }

    throw new InvalidOperationException($"The server stopped before answering request {id}.");
}

// Constraint 13 (#1): stdout carries only MCP messages.
static JsonElement Parse(string line)
{
    try
    {
        var message = JsonElement.Parse(line);
        Check(message.TryGetProperty("jsonrpc", out var version) && version.GetString() == "2.0", $"Not a JSON-RPC message on stdout: {line}");
        return message;
    }
    catch (JsonException)
    {
        throw new InvalidOperationException($"Not JSON on stdout: {line}");
    }
}

static void Check([DoesNotReturnIf(false)] bool ok, string message)
{
    if (!ok)
    {
        throw new InvalidOperationException(message);
    }
}
