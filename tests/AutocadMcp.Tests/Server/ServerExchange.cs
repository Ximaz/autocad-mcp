using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using AutocadMcp.Server;
using AutocadMcp.Shared;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace AutocadMcp.Tests.Server;

/// <summary>Runs the real server, with test tools.</summary>
internal static class ServerExchange
{
    // WithTools<T> has no option to disallow other properties, so test tools are made one by one.
    private static readonly McpServerToolCreateOptions Options = new()
    {
        SchemaCreateOptions = new AIJsonSchemaCreateOptions
        {
            TransformOptions = new AIJsonSchemaTransformOptions { DisallowAdditionalProperties = true },
        },
    };

    /// <summary>A tool made from a method of the type, on the target if it isn't static.</summary>
    public static McpServerTool Tool(Type type, string method, object? target = null) =>
        McpServerTool.Create(type.GetMethod(method)!, target, Options);

    /// <summary>
    /// Sends the messages one at a time, and returns each request's result. The server has stopped
    /// when this returns, so its log folder can be deleted.
    /// </summary>
    public static async Task<List<JsonNode>> ExchangeAsync(
        string folder, Action<IMcpServerBuilder> addTools, string[] messages, CancellationToken token)
    {
        var input = new Pipe();
        var output = new Pipe();
        var run = ServerHost.RunAsync(
            new LogFile("server", folder, 1, TimeProvider.System),
            server => addTools(server.WithStreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream())));
        using var answers = new StreamReader(output.Reader.AsStream());
        var results = new List<JsonNode>();
        try
        {
            foreach (var message in messages)
            {
                await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), token);
                if (JsonNode.Parse(message)!["id"] is not null)
                {
                    var answer = await answers.ReadLineAsync(token);
                    results.Add(JsonNode.Parse(answer!)!["result"] ?? throw new InvalidOperationException(answer));
                }
            }
        }
        finally
        {
            await input.Writer.CompleteAsync();
            await run.WaitAsync(token);
        }

        return results;
    }
}
