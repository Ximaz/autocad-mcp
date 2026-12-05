using System.Text.Json;

namespace AutocadMcp.Protocol;

/// <summary>
/// The server's end of the pipe: sends requests to the plugin and gives back its answers. It
/// connects for the first request, and again after losing the connection. All other requests
/// use the open connection directly, without looking for the pipe or checking anything first.
/// </summary>
/// <param name="findPipe">
/// Gives the pipe's name, like <see cref="PipeNames.Find()"/>. It is only called to connect,
/// and a second time if it throws a <see cref="ProtocolException"/>.
/// </param>
/// <param name="hello">The first message on each connection.</param>
/// <param name="log">Can be called by several threads at once, and must never throw.</param>
public sealed class PipeClient(Func<string> findPipe, Hello hello, Action<string> log) : IAsyncDisposable
{
    private static readonly TimeSpan FindRetryDelay = TimeSpan.FromMilliseconds(250);

    // The plugin has the same time limit, but starts counting later. Its answer says more than
    // a timeout (like "busy"), so this gives it time to arrive.
    private static readonly TimeSpan AnswerMargin = TimeSpan.FromSeconds(1);

    // The lock for the five fields below it.
    private readonly object gate = new();
    private Task<ClientConnection>? connecting;
    private ClientConnection? opened;
    private Task reading = Task.CompletedTask;
    private bool stopped;
    private string? pluginVersion;

    private readonly CancellationTokenSource stopping = new();
    private long lastId;

    /// <summary>The version of the plugin of the last connection, or null before the first one.</summary>
    public string? PluginVersion
    {
        get
        {
            lock (gate)
            {
                return pluginVersion;
            }
        }
    }

    /// <summary>
    /// Never sends a request twice, because that could change the drawing twice. After
    /// <see cref="ErrorCode.ConnectionLost"/>, <see cref="ErrorCode.Timeout"/> or
    /// <see cref="ErrorCode.Cancelled"/>, the request may still have run.
    /// </summary>
    /// <param name="method">The plugin's method to run.</param>
    /// <param name="parameters">A JSON object.</param>
    /// <param name="drawingId">The drawing to run in. Null for methods that use none.</param>
    /// <param name="timeoutMs">For the whole request, including connecting. The answer can take 1 more second.</param>
    /// <param name="progress">Runs on the thread that reads the answers, so it must be fast and never throw.</param>
    /// <param name="cancellationToken">Also cancels the request in the plugin.</param>
    /// <returns>The plugin's answer, or an error if there is none. Connection errors don't throw.</returns>
    public async Task<Response> SendAsync(
        string method,
        JsonElement parameters,
        string? drawingId,
        int timeoutMs,
        IProgress<Progress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);

        var request = new Request
        {
            Id = Interlocked.Increment(ref lastId),
            Method = method,
            Params = parameters,
            DrawingId = drawingId,
            TimeoutMs = timeoutMs,
        };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs) + AnswerMargin);
        try
        {
            var current = await GetConnectionAsync().WaitAsync(limit.Token).ConfigureAwait(false);
            return await current.SendAsync(request, progress, limit.Token).ConfigureAwait(false);
        }
        catch (ProtocolException e)
        {
            return Response.Failure(request.Id, e.Code, e.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Response.Failure(request.Id, ErrorCode.Cancelled, "The request was cancelled, but may still have run.");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return Response.Failure(
                request.Id,
                ErrorCode.Timeout,
                $"AutoCAD did not answer within {timeoutMs} ms. The request was cancelled, but may still have run.");
        }
    }

    /// <summary>
    /// Closes the connection. Pending requests get <see cref="ErrorCode.ConnectionLost"/>.
    /// Nothing is logged after this returns.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task? last;
        lock (gate)
        {
            if (stopped)
            {
                return;
            }

            stopped = true;
            last = connecting;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        if (last is not null)
        {
            await last.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (opened is not null)
        {
            await opened.DisposeAsync().ConfigureAwait(false);

            // Its reading side then logs that the connection closed.
            await reading.ConfigureAwait(false);
        }

        stopping.Dispose();
    }

    // Requests sent at the same time share the same attempt. Cancelling one of them doesn't stop it.
    private Task<ClientConnection> GetConnectionAsync()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);

            if (connecting is null || connecting.IsFaulted || opened is { IsClosed: true })
            {
                opened = null;
                connecting = ConnectAsync();
            }

            return connecting;
        }
    }

    private async Task<ClientConnection> ConnectAsync()
    {
        try
        {
            var pipeName = await FindPipeAsync().ConfigureAwait(false);
            var connection = new ClientConnection(pipeName, log);
            var ack = await connection.OpenAsync(hello, stopping.Token).ConfigureAwait(false);
            log($"Connected to {pipeName}.");
            var run = connection.RunAsync();
            lock (gate)
            {
                opened = connection;
                reading = run;
                pluginVersion = ack.PluginVersion;
            }

            return connection;
        }
        catch (Exception e) when (e is not ProtocolException)
        {
            // With the message: no request was sent yet. The plugin's handshake only has versions,
            // its language and method names.
            log($"Could not connect to AutoCAD: {e.GetType().Name}: {e.Message}");
            throw new ProtocolException(ErrorCode.NotReady, e switch
            {
                UnauthorizedAccessException =>
                    "Access to AutoCAD was denied. AutoCAD and this server must both run as administrator, or neither.",
                TimeoutException =>
                    "AutoCAD did not accept the connection in time. It may be closing or not responding, or "
                    + $"{PipeHost.MaxConnections} other clients may be connected, which is the limit.",
                _ => $"Could not connect to AutoCAD: {e.Message}",
            });
        }
    }

    private async Task<string> FindPipeAsync()
    {
        try
        {
            return findPipe();
        }
        catch (ProtocolException)
        {
            // The pipe's name can disappear for an instant, if all its listeners are between two clients.
            await Task.Delay(FindRetryDelay, stopping.Token).ConfigureAwait(false);
            return findPipe();
        }
    }
}
