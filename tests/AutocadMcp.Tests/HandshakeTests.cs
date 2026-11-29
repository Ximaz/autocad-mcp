using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

/// <summary>Uses real pipes, so it also covers closing one side just after it sends a message.</summary>
public sealed class HandshakeTests : IAsyncLifetime
{
    // Longer than the handshake's own limit (5 seconds).
    private const int LimitMs = 20_000;

    // Sending this waits until the other side reads it.
    private static readonly string TooBigForTheBuffer = new('a', 8 * 1024 * 1024);

    private readonly NamedPipeServerStream pluginPipe;
    private readonly NamedPipeClientStream serverPipe;
    private readonly MessageConnection plugin;
    private readonly MessageConnection server;

    public HandshakeTests()
    {
        // Short: on macOS, the name is part of a path limited to 104 characters.
        var name = $"amcp-{Guid.NewGuid():N}";
        const PipeOptions options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        pluginPipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, options);
        serverPipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, options);
        plugin = new MessageConnection(pluginPipe);
        server = new MessageConnection(serverPipe);
    }

    public async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        await Task.WhenAll(pluginPipe.WaitForConnectionAsync(token), serverPipe.ConnectAsync(LimitMs, token));
    }

    public async ValueTask DisposeAsync()
    {
        await plugin.DisposeAsync();
        await server.DisposeAsync();
        await pluginPipe.DisposeAsync();
        await serverPipe.DisposeAsync();
    }

    [Fact(Timeout = LimitMs)]
    public async Task Equal_versions_connect_and_the_connection_stays_open()
    {
        var token = TestContext.Current.CancellationToken;

        var accept = Handshake.AcceptAsync(plugin, Ack(1), token);
        var ack = await Handshake.ConnectAsync(server, Hello(1), token);

        Assert.Equal(Hello(1), await accept);
        Assert.Equal("25.1s", ack.AutocadVersion);
        Assert.Equal(["a", "b"], ack.Methods);

        var write = server.WriteAsync(new Cancel { Id = 1 }, token);
        Assert.Equal(new Cancel { Id = 1 }, await plugin.ReadAsync(token));
        await write;
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task Different_versions_are_refused_on_both_sides(int serverVersion, int pluginVersion)
    {
        var token = TestContext.Current.CancellationToken;

        var accept = Handshake.AcceptAsync(plugin, Ack(pluginVersion), token);
        var connect = Handshake.ConnectAsync(server, Hello(serverVersion), token);

        AssertMismatch(await Assert.ThrowsAsync<ProtocolException>(() => connect), serverVersion, pluginVersion);
        AssertMismatch(await Assert.ThrowsAsync<ProtocolException>(() => accept), serverVersion, pluginVersion);
        Assert.False(pluginPipe.IsConnected);
        Assert.False(serverPipe.IsConnected);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task The_plugin_sends_the_mismatch_then_closes(int serverVersion, int pluginVersion)
    {
        var token = TestContext.Current.CancellationToken;

        var accept = Handshake.AcceptAsync(plugin, Ack(pluginVersion), token);
        await server.WriteAsync(Hello(serverVersion), token);
        var ack = Assert.IsType<HelloAck>(await server.ReadAsync(token));

        Assert.Equal(pluginVersion, ack.ProtocolVersion);
        Assert.Equal(ErrorCode.VersionMismatch, ack.Error?.Code);
        Assert.Contains($"protocol version {serverVersion},", ack.Error?.Message, StringComparison.Ordinal);
        Assert.Contains($"plugin uses version {pluginVersion}.", ack.Error?.Message, StringComparison.Ordinal);
        Assert.Null(await server.ReadAsync(token));
        await Assert.ThrowsAsync<ProtocolException>(() => accept);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_server_checks_the_version_itself()
    {
        var token = TestContext.Current.CancellationToken;

        var connect = Handshake.ConnectAsync(server, Hello(1), token);
        await plugin.ReadAsync(token);
        await plugin.WriteAsync(Ack(2), token);

        AssertMismatch(await Assert.ThrowsAsync<ProtocolException>(() => connect), 1, 2);
        Assert.Null(await plugin.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_server_reports_any_error_from_the_plugin()
    {
        var token = TestContext.Current.CancellationToken;
        var error = new ProtocolError { Code = ErrorCode.Busy, Message = "Too many connections" };

        var connect = Handshake.ConnectAsync(server, Hello(1), token);
        await plugin.ReadAsync(token);
        await plugin.WriteAsync(Ack(1) with { Error = error }, token);

        var exception = await Assert.ThrowsAsync<ProtocolException>(() => connect);
        Assert.Equal((error.Code, error.Message), (exception.Code, exception.Message));
        Assert.Null(await plugin.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_plugin_rejects_a_request_before_hello_without_answering()
    {
        var token = TestContext.Current.CancellationToken;
        var request = new Request { Id = 1, Method = "a", Params = JsonSerializer.SerializeToElement(1), TimeoutMs = 1 };

        var accept = Handshake.AcceptAsync(plugin, Ack(1), token);
        await server.WriteAsync(request, token);

        await Assert.ThrowsAsync<InvalidDataException>(() => accept);
        Assert.Null(await server.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_server_rejects_any_other_answer()
    {
        var token = TestContext.Current.CancellationToken;

        var connect = Handshake.ConnectAsync(server, Hello(1), token);
        await plugin.ReadAsync(token);
        await plugin.WriteAsync(Hello(1), token);

        await Assert.ThrowsAsync<InvalidDataException>(() => connect);
        Assert.Null(await plugin.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Invalid_json_closes_the_connection()
    {
        var token = TestContext.Current.CancellationToken;

        var accept = Handshake.AcceptAsync(plugin, Ack(1), token);
        await serverPipe.WriteAsync(new byte[] { 2, 0, 0, 0, (byte)'{', (byte)'}' }, token);

        await Assert.ThrowsAsync<JsonException>(() => accept);
        Assert.Null(await server.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_plugin_notices_that_the_server_left()
    {
        var token = TestContext.Current.CancellationToken;

        var accept = Handshake.AcceptAsync(plugin, Ack(1), token);
        await server.DisposeAsync();

        await Assert.ThrowsAsync<EndOfStreamException>(() => accept);
        Assert.False(pluginPipe.IsConnected);
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_server_notices_that_the_plugin_left()
    {
        var token = TestContext.Current.CancellationToken;

        var connect = Handshake.ConnectAsync(server, Hello(1), token);
        await plugin.ReadAsync(token);
        await plugin.DisposeAsync();

        await Assert.ThrowsAsync<EndOfStreamException>(() => connect);
        Assert.False(serverPipe.IsConnected);
    }

    [Fact(Timeout = LimitMs)]
    public async Task Cancelling_stops_at_once_and_is_not_reported_as_a_timeout()
    {
        var token = TestContext.Current.CancellationToken;
        var time = Stopwatch.StartNew();
        using var cancel = new CancellationTokenSource();

        var accept = Handshake.AcceptAsync(plugin, Ack(1), cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accept);
        Assert.InRange(time.Elapsed.TotalSeconds, 0, 4);
        Assert.Null(await server.ReadAsync(token));
    }

    // The exception depends on the system, but it must not be a timeout.
    [Fact(Timeout = LimitMs)]
    public async Task Closing_our_own_side_is_not_reported_as_a_timeout()
    {
        var token = TestContext.Current.CancellationToken;
        var time = Stopwatch.StartNew();

        var accept = Handshake.AcceptAsync(plugin, Ack(1), token);
        await plugin.DisposeAsync();

        Assert.IsNotType<TimeoutException>(await Assert.ThrowsAnyAsync<Exception>(() => accept));
        Assert.InRange(time.Elapsed.TotalSeconds, 0, 4);
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_read_stopped_by_the_system_is_not_reported_as_a_timeout()
    {
        await using var stream = new StoppedStream();
        await using var connection = new MessageConnection(stream);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Handshake.AcceptAsync(connection, Ack(1), TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_plugin_waits_5_seconds_for_hello()
    {
        var token = TestContext.Current.CancellationToken;

        await AssertStopsAfter5Seconds(() => Handshake.AcceptAsync(plugin, Ack(1), token));

        Assert.Null(await server.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_server_waits_5_seconds_for_the_answer()
    {
        var token = TestContext.Current.CancellationToken;

        var connect = AssertStopsAfter5Seconds(() => Handshake.ConnectAsync(server, Hello(1), token));
        Assert.Equal(Hello(1), await plugin.ReadAsync(token));
        await connect;

        Assert.Null(await plugin.ReadAsync(token));
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_limit_also_stops_an_answer_that_is_never_read(int pluginVersion)
    {
        var token = TestContext.Current.CancellationToken;
        var ack = Ack(pluginVersion) with { Methods = [TooBigForTheBuffer] };

        var accept = AssertStopsAfter5Seconds(() => Handshake.AcceptAsync(plugin, ack, token));
        await server.WriteAsync(Hello(1), token);
        await accept;

        Assert.False(pluginPipe.IsConnected);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => plugin.WriteAsync(new Cancel { Id = 1 }, token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_limit_also_stops_a_hello_that_is_never_read()
    {
        var token = TestContext.Current.CancellationToken;
        var hello = Hello(1) with { ClientName = TooBigForTheBuffer };

        await AssertStopsAfter5Seconds(() => Handshake.ConnectAsync(server, hello, token));

        Assert.False(serverPipe.IsConnected);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.WriteAsync(new Cancel { Id = 1 }, token));
    }

    // The message gives the exact limit. The time shows that it was really applied.
    private static async Task AssertStopsAfter5Seconds(Func<Task> handshake)
    {
        var time = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<TimeoutException>(handshake);
        Assert.Contains("more than 5 seconds", exception.Message, StringComparison.Ordinal);
        Assert.InRange(time.Elapsed.TotalSeconds, 4.9, 10);
    }

    private static Hello Hello(int version) =>
        new() { ProtocolVersion = version, ClientName = "server", ClientVersion = "0.1.0" };

    private static HelloAck Ack(int version) => new()
    {
        ProtocolVersion = version,
        PluginVersion = "0.1.0",
        AutocadVersion = "25.1s",
        Locale = "FRA",
        Methods = ["a", "b"],
    };

    private static void AssertMismatch(ProtocolException exception, int serverVersion, int pluginVersion)
    {
        Assert.Equal(ErrorCode.VersionMismatch, exception.Code);
        Assert.Contains($"protocol version {serverVersion},", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"plugin uses version {pluginVersion}.", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>On Windows, a pipe read can end like this when the system stops it, without being cancelled.</summary>
    private sealed class StoppedStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new OperationCanceledException());
    }
}
