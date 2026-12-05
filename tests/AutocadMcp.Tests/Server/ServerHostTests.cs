using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using AutocadMcp.Server;
using AutocadMcp.Shared;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xunit;

namespace AutocadMcp.Tests.Server;

public sealed class ServerHostTests : IDisposable
{
    private const int LimitMs = 60_000;

    private readonly string folder = Directory.CreateTempSubdirectory("autocad-mcp-tests-").FullName;

    public void Dispose() => TestFolder.Delete(folder);

    [Theory(Timeout = LimitMs)]
    [InlineData("stops")]
    [InlineData("ignores")]
    public async Task When_the_client_leaves_running_tools_are_cancelled_and_never_delay_the_exit(string tool)
    {
        var tools = new SlowTools();
        var input = new Pipe();
        var output = new Pipe();
        var run = ServerHost.RunAsync(
            new LogFile("server", folder, 1, TimeProvider.System),
            server => server
                .WithStreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream())
                .WithTools(tools),
            settings: new Settings { AuditFolder = Path.Combine(folder, "audit") });
        await input.Writer.WriteAsync(
            Encoding.UTF8.GetBytes(
                $$$$"""
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
                {"jsonrpc":"2.0","method":"notifications/initialized"}
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"{{{{tool}}}}","arguments":{}}}

                """),
            TestContext.Current.CancellationToken);
        await tools.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(tools.Cancelled.Task.IsCompleted);

        var time = Stopwatch.StartNew();
        await input.Writer.CompleteAsync();
        await run.WaitAsync(TestContext.Current.CancellationToken);

        Assert.True(time.Elapsed < TimeSpan.FromSeconds(2), $"It stopped after {time.Elapsed}.");
        await tools.Cancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    private sealed class SlowTools
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        [McpServerTool(Name = "stops")]
        public async Task<string> StopsAsync(CancellationToken cancellationToken)
        {
            Started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                Cancelled.SetResult();
            }

            return "done";
        }

        [McpServerTool(Name = "ignores")]
        public async Task<string> IgnoresAsync(CancellationToken cancellationToken)
        {
            await using var registration = cancellationToken.Register(Cancelled.SetResult);
            Started.SetResult();

            // It never ends: the SDK would log that, maybe while the test deletes its folder.
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return "done";
        }
    }
}
