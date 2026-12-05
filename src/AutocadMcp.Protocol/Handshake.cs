namespace AutocadMcp.Protocol;

/// <summary>
/// The first exchange on a connection: it checks that the server and the plugin use the same
/// protocol version. If it fails for any reason, the connection is closed.
/// </summary>
public static class Handshake
{
    /// <summary>Must be the same on both sides. Add 1 for each breaking change.</summary>
    /// <remarks>2: requests name their drawing (SRV-12). A plugin of version 1 would use the active one.</remarks>
    public const int ProtocolVersion = 2;

    // For the whole exchange, on each side.
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(5);

    /// <summary>The server's side: sends <paramref name="hello"/> and waits for the answer.</summary>
    /// <exception cref="ProtocolException">The plugin refused the connection, or its version is different.</exception>
    /// <exception cref="TimeoutException">The exchange took too long.</exception>
    public static Task<HelloAck> ConnectAsync(
        MessageConnection connection, Hello hello, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(hello);

        return RunAsync(connection, ExchangeAsync, cancellationToken);

        async Task<HelloAck> ExchangeAsync(CancellationToken token)
        {
            await connection.WriteAsync(hello, token).ConfigureAwait(false);
            var ack = await ReadAsync<HelloAck>(connection, token).ConfigureAwait(false);
            if (ack.Error is { } error)
            {
                throw new ProtocolException(error.Code, error.Message);
            }

            return ack.ProtocolVersion == hello.ProtocolVersion ? ack : throw VersionMismatch(hello, ack);
        }
    }

    /// <summary>The plugin's side: waits for <see cref="Hello"/> and answers with <paramref name="ack"/>.</summary>
    /// <exception cref="ProtocolException">The versions are different. The server was told.</exception>
    /// <exception cref="TimeoutException">The exchange took too long.</exception>
    public static Task<Hello> AcceptAsync(
        MessageConnection connection, HelloAck ack, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(ack);

        return RunAsync(connection, ExchangeAsync, cancellationToken);

        async Task<Hello> ExchangeAsync(CancellationToken token)
        {
            var hello = await ReadAsync<Hello>(connection, token).ConfigureAwait(false);
            if (hello.ProtocolVersion != ack.ProtocolVersion)
            {
                var mismatch = VersionMismatch(hello, ack);
                var error = new ProtocolError { Code = mismatch.Code, Message = mismatch.Message };
                await connection.WriteAsync(ack with { Error = error }, token).ConfigureAwait(false);
                throw mismatch;
            }

            await connection.WriteAsync(ack, token).ConfigureAwait(false);
            return hello;
        }
    }

    private static async Task<T> RunAsync<T>(
        MessageConnection connection, Func<CancellationToken, Task<T>> exchange, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeLimit);
        try
        {
            return await exchange(limit.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            if (e is OperationCanceledException && limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The handshake took more than {TimeLimit.Seconds} seconds.", e);
            }

            throw;
        }
    }

    private static async Task<T> ReadAsync<T>(MessageConnection connection, CancellationToken cancellationToken)
        where T : Message =>
        await connection.ReadAsync(cancellationToken).ConfigureAwait(false) switch
        {
            T message => message,
            null => throw new EndOfStreamException("The connection was closed during the handshake."),
            var other => throw new InvalidDataException($"Expected {typeof(T).Name}, but received {other.GetType().Name}."),
        };

    private static ProtocolException VersionMismatch(Hello hello, HelloAck ack) =>
        new(
            ErrorCode.VersionMismatch,
            $"The server uses protocol version {hello.ProtocolVersion}, but the AutoCAD plugin uses version "
            + $"{ack.ProtocolVersion}. Install both from the same release.");
}
