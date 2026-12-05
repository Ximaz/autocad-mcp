using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;

namespace AutocadMcp.Protocol;

/// <summary>
/// The plugin's end of the pipe: passes the clients' requests to the handler and sends back
/// its answers. Exceptions never leave it: they are logged.
/// </summary>
/// <remarks>
/// AutoCAD and the server must both run as administrator, or neither: if only AutoCAD does,
/// the server can't open its pipe.
/// </remarks>
/// <param name="pipeName">See <see cref="PipeNames"/>.</param>
/// <param name="ack">The answer to each client's <see cref="Hello"/>.</param>
/// <param name="handler">
/// Runs on a background thread, several times at once. Its token is cancelled if the client
/// cancels the request or leaves, or if the host stops. The host sets the response's ID. Its
/// progress sends at most one update every 500 ms, and always the last one, where done equals
/// total: report it at the end.
/// </param>
/// <param name="log">Can be called by several threads at once, and must never throw.</param>
/// <param name="time">Measures the time between two updates. Without it, the system's clock.</param>
public sealed class PipeHost(
    string pipeName,
    HelloAck ack,
    Func<Request, CancellationToken, IProgress<Progress>, Task<Response>> handler,
    Action<string> log,
    TimeProvider? time = null) : IAsyncDisposable
{
    /// <summary>How many clients can be connected at once. Others wait for one to leave.</summary>
    public const int MaxConnections = 4;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource stopping = new();
    private Task listeners = Task.CompletedTask;
    private int clients;

    /// <summary>How many clients are connected now, including those not past the handshake.</summary>
    public int Clients => Volatile.Read(ref clients);

    /// <summary>Clients can connect as soon as this returns, unless the log says otherwise.</summary>
    public void Start() =>
        listeners = Task.WhenAll(Enumerable.Range(0, MaxConnections).Select(_ => ListenAsync()));

    /// <summary>
    /// Stops: answers the pending requests with <see cref="ErrorCode.Cancelled"/>, then closes
    /// the connections. Doesn't wait for the handlers: they may need the thread that called this.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!stopping.IsCancellationRequested)
        {
            await stopping.CancelAsync().ConfigureAwait(false);
        }

        await listeners.ConfigureAwait(false);
        stopping.Dispose();
    }

    // Serves one client at a time.
    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD, and the host must keep listening.")]
    private async Task ListenAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                // Windows also counts closed connections that the client still holds open. So the
                // limit is the number of listeners, not the number of pipe instances.
                var pipe = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await using (pipe.ConfigureAwait(false))
                {
                    await pipe.WaitForConnectionAsync(stopping.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref clients);
                    try
                    {
                        var connection = new MessageConnection(pipe);
                        await using (connection.ConfigureAwait(false))
                        {
                            await new HostConnection(connection, handler, log, time ?? TimeProvider.System).RunAsync(ack, stopping.Token)
                                .ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref clients);
                    }
                }
            }
            catch (Exception e) when (!stopping.IsCancellationRequested)
            {
                // With the message: HostConnection catches its own errors, so this is the pipe's.
                log($"Could not accept a client on {pipeName}: {e.GetType().Name}: {e.Message}");
                await Task.Delay(RetryDelay, stopping.Token)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (Exception)
            {
                // The host is stopping.
            }
        }
    }
}
