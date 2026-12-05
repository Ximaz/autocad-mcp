using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace AutocadMcp.Protocol;

/// <summary>One client of <see cref="PipeHost"/>.</summary>
internal sealed class HostConnection(
    MessageConnection connection,
    Func<Request, CancellationToken, IProgress<Progress>, Task<Response>> handler,
    Action<string> log,
    TimeProvider time)
{
    // For the last answers, if the client doesn't read them. The plugin has 2 seconds to stop.
    private static readonly TimeSpan CloseTimeLimit = TimeSpan.FromSeconds(1);

    // PROTO-06: each request sends at most one update in this time, so a fast loop can't flood
    // the pipe. Its last update (done = total) is always sent.
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);

    // The requests without an answer yet. Only the code that removes a request from here may
    // answer it, so each one gets a single answer. Also the lock for itself and for closed.
    private readonly Dictionary<long, CancellationTokenSource> pending = [];
    private bool closed;

    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD. A broken connection is only logged.")]
    public async Task RunAsync(HelloAck ack, CancellationToken stopping)
    {
        var reading = Task.CompletedTask;
        try
        {
            await Handshake.AcceptAsync(connection, ack, stopping).ConfigureAwait(false);
            log("A client connected.");

            // Stopping only ends the wait. Cancelling the read would close the connection before
            // the last answers are sent.
            reading = ReadAllAsync();
            await reading.WaitAsync(stopping).ConfigureAwait(false);
            log("A client disconnected.");
        }
        catch (Exception e)
        {
            log(stopping.IsCancellationRequested
                ? "Closed a connection: the host is stopping."
                : $"Closed a connection: {ExceptionText.ForLog(e)}");
        }

        await CloseAsync().ConfigureAwait(false);
        await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task ReadAllAsync()
    {
        while (true)
        {
            try
            {
                switch (await connection.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    case null:
                        return;
                    case Request request:
                        Begin(request);
                        break;
                    case Cancel cancel:
                        CancelRequest(cancel.Id);
                        break;
                    case var other:
                        throw new InvalidDataException($"Unexpected {other.GetType().Name}.");
                }
            }
            catch (JsonException e)
            {
                log($"Ignored an invalid message: {ExceptionText.ForLog(e)}");
            }
        }
    }

    private void Begin(Request request)
    {
        CancellationTokenSource cancel;
        lock (pending)
        {
            if (closed)
            {
                return;
            }

            if (pending.ContainsKey(request.Id))
            {
                throw new InvalidDataException($"Request {request.Id} is already running.");
            }

            // Never disposed: a cancellation could still be using it. It has nothing to free,
            // because it has no timer and its WaitHandle isn't used.
            cancel = new CancellationTokenSource();
            pending.Add(request.Id, cancel);
        }

        // On another thread, so a slow handler can't delay the next messages, like its own cancel.
        _ = Task.Run(() => AnswerAsync(request, cancel.Token));
    }

    private void CancelRequest(long id)
    {
        CancellationTokenSource? cancel;
        lock (pending)
        {
            // It may already have its answer.
            if (!pending.TryGetValue(id, out cancel))
            {
                return;
            }
        }

        // Not Cancel(), which runs the handler's own code here, with its exceptions.
        _ = cancel.CancelAsync();
    }

    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD. The client gets an error instead.")]
    private async Task AnswerAsync(Request request, CancellationToken cancellationToken)
    {
        Response response;
        try
        {
            response = request.TimeoutMs > 0
                ? await handler(request, cancellationToken, new Reporter(this, request.Id, time)).ConfigureAwait(false)
                : Response.Failure(request.Id, ErrorCode.InvalidArguments, "timeoutMs must be greater than 0.");
            response = response with { Id = request.Id };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            response = Response.Failure(request.Id, ErrorCode.Cancelled, "The request was cancelled.");
        }
        catch (Exception e)
        {
            log($"Request {request.Id} failed: {ExceptionText.ForLog(e)}");
            response = Response.Failure(request.Id, ErrorCode.HandlerFailed, $"{e.GetType().Name}: {e.Message}");
        }

        lock (pending)
        {
            if (!pending.Remove(request.Id))
            {
                return;
            }
        }

        try
        {
            await connection.WriteAsync(response, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Too large, or it can't be written as JSON. If the connection is closed, this also fails.
            log($"Could not send the answer to request {request.Id}: {ExceptionText.ForLog(e)}");
            var code = e is ProtocolException known ? known.Code : ErrorCode.HandlerFailed;
            await TrySendAsync(Response.Failure(request.Id, code, $"{e.GetType().Name}: {e.Message}")).ConfigureAwait(false);
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD. The reading side ends a broken connection.")]
    private async Task TrySendAsync(Message message)
    {
        try
        {
            await connection.WriteAsync(message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            log($"Could not send {message.GetType().Name}: {ExceptionText.ForLog(e)}");
        }
    }

    private async Task CloseAsync()
    {
        KeyValuePair<long, CancellationTokenSource>[] unanswered;
        lock (pending)
        {
            closed = true;
            unanswered = [.. pending];
            pending.Clear();
        }

        foreach (var (_, cancel) in unanswered)
        {
            _ = cancel.CancelAsync();
        }

        try
        {
            using var limit = new CancellationTokenSource(CloseTimeLimit);
            foreach (var (id, _) in unanswered)
            {
                await connection.WriteAsync(
                    Response.Failure(id, ErrorCode.Cancelled, "The connection to AutoCAD is closing."), limit.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client left, or isn't reading.
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Reporter(HostConnection owner, long id, TimeProvider time) : IProgress<Progress>
    {
        // When the last update was sent. Uses the owner's lock.
        private long? sent;

        // Doesn't wait: handlers can call this on AutoCAD's main thread.
        public void Report(Progress value)
        {
            lock (owner.pending)
            {
                if (!owner.pending.ContainsKey(id))
                {
                    return;
                }

                var now = time.GetTimestamp();
                if (value.Done < value.Total && sent is { } last && time.GetElapsedTime(last, now) < ProgressInterval)
                {
                    return;
                }

                sent = now;
            }

            _ = owner.TrySendAsync(new ProgressMessage { Id = id, Progress = value });
        }
    }
}
