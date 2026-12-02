using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using AutocadMcp.Server;
using AutocadMcp.Shared;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

/// <summary>Runs the real server, with test tools.</summary>
/// <param name="folder">For the server's log.</param>
/// <param name="addTools">Adds the test tools.</param>
/// <param name="findAutocad">Gives the name of the plugin's pipe.</param>
internal sealed class ServerExchange(string folder, Action<IMcpServerBuilder> addTools, Func<string>? findAutocad = null)
    : IAsyncDisposable
{
    /// <summary>The first two messages of a 2025 client.</summary>
    public const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";

    /// <inheritdoc cref="Initialize"/>
    public const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";

    // WithTools<T> has no option to disallow other properties, so test tools are made one by one.
    private static readonly McpServerToolCreateOptions Options = new()
    {
        SchemaCreateOptions = new AIJsonSchemaCreateOptions
        {
            TransformOptions = new AIJsonSchemaTransformOptions { DisallowAdditionalProperties = true },
        },
    };

    private readonly Pipe input = new();
    private readonly Pipe output = new();
    private Task? run;
    private StreamReader? answers;

    /// <summary>A tool made from a method of the type, on the target if it isn't static.</summary>
    public static McpServerTool Tool(Type type, string method, object? target = null) =>
        McpServerTool.Create(type.GetMethod(method)!, target, Options);

    /// <summary>Sends the messages one at a time, and returns each request's result.</summary>
    public static async Task<List<JsonNode>> ExchangeAsync(
        string folder, Action<IMcpServerBuilder> addTools, string[] messages, CancellationToken token)
    {
        await using var server = new ServerExchange(folder, addTools);
        var results = new List<JsonNode>();
        foreach (var message in messages)
        {
            if (await server.SendAsync(message, token) is { } result)
            {
                results.Add(result);
            }
        }

        return results;
    }

    /// <summary>Sends the message. Returns the result if it's a request.</summary>
    public async Task<JsonNode?> SendAsync(string message, CancellationToken token)
    {
        await WriteAsync(message, token);
        if (JsonNode.Parse(message)!["id"] is null)
        {
            return null;
        }

        var answer = await answers!.ReadLineAsync(token);
        return JsonNode.Parse(answer!)!["result"] ?? throw new InvalidOperationException(answer);
    }

    /// <summary>Sends the message without waiting for an answer. Starts the server for the first one.</summary>
    public async Task WriteAsync(string message, CancellationToken token)
    {
        if (run is null)
        {
            answers = new StreamReader(output.Reader.AsStream());
            run = ServerHost.RunAsync(
                new LogFile("server", folder, 1, TimeProvider.System),
                server => addTools(server.WithStreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream())),
                findAutocad);
        }

        await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), token);
    }

    /// <summary>Stops the server, which waits for its calls, and returns the answers that weren't read.</summary>
    public async Task<IReadOnlyList<string>> StopAsync(CancellationToken token)
    {
        await input.Writer.CompleteAsync();
        if (run is null)
        {
            return [];
        }

        await run.WaitAsync(token);
        await output.Writer.CompleteAsync();
        return (await answers!.ReadToEndAsync(token)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Only after <see cref="StopAsync"/>. While the server runs, Windows can refuse to open the
    /// file, and reading it could make the server lose a line.
    /// </summary>
    public string ReadLog()
    {
        Assert.True(run?.IsCompletedSuccessfully);
        return string.Concat(Directory.GetFiles(folder).Select(File.ReadAllText));
    }

    /// <summary>Stops the server, so that its log folder can be deleted.</summary>
    public async ValueTask DisposeAsync()
    {
        await input.Writer.CompleteAsync();
        if (run is not null)
        {
            await run.WaitAsync(TestContext.Current.CancellationToken);
        }

        answers?.Dispose();
    }
}
