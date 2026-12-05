using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;

namespace AutocadMcp.Protocol;

/// <summary>One connection of <see cref="PipeClient"/>.</summary>
internal sealed class ClientConnection : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeLimit = TimeSpan.FromSeconds(2);

    private readonly NamedPipeClientStream pipe;
    private readonly MessageConnection connection;
    private readonly Action<string> log;

    // The requests without an answer yet. Also the lock for itself and for closed.
    private readonly Dictionary<long, (TaskCompletionSource<Response> Answer, IProgress<Progress>? Progress)> pending = [];
    private bool closed;

    public ClientConnection(string pipeName, Action<string> log)
    {
        pipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        connection = new MessageConnection(pipe);
        this.log = log;
    }

    /// <summary>True as soon as the reading side sees that the connection is lost.</summary>
    public bool IsClosed
    {
        get
        {
            lock (pending)
            {
                return closed;
            }
        }
    }

    /// <summary>Connects. If this fails, the pipe is closed.</summary>
    /// <returns>The plugin's answer to the handshake.</returns>
    public async Task<HelloAck> OpenAsync(Hello hello, CancellationToken cancellationToken)
    {
        try
        {
            // If the pipe disappears, this keeps trying until the time limit.
            await pipe.ConnectAsync(ConnectTimeLimit, cancellationToken).ConfigureAwait(false);
            return await Handshake.ConnectAsync(connection, hello, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Reads the answers until the connection closes. Never throws.</summary>
    [SuppressMessage("Design", "CA1031", Justification = "Whatever the error, the pending requests need an answer.")]
    public async Task RunAsync()
    {
        try
        {
            await ReadAllAsync().ConfigureAwait(false);
            log("AutoCAD closed the connection.");
        }
        catch (Exception e)
        {
            log($"Lost the connection to AutoCAD: {ExceptionText.ForLog(e)}");
        }

        KeyValuePair<long, (TaskCompletionSource<Response> Answer, IProgress<Progress>? Progress)>[] unanswered;
        lock (pending)
        {
            closed = true;
            unanswered = [.. pending];
            pending.Clear();
        }

        foreach (var (id, request) in unanswered)
        {
            request.Answer.SetResult(Lost(id));
        }

        await DisposeAsync().ConfigureAwait(false);
    }

    /// <exception cref="ProtocolException">The request is too large. It was not sent.</exception>
    /// <exception cref="OperationCanceledException">Only if <paramref name="cancellationToken"/> is cancelled.</exception>
    public async Task<Response> SendAsync(
        Request request, IProgress<Progress>? progress, CancellationToken cancellationToken)
    {
        // Without this option, the caller's code would run on the thread that reads the answers.
        var answer = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (pending)
        {
            if (closed)
            {
                return Lost(request.Id);
            }

            pending.Add(request.Id, (answer, progress));
        }

        try
        {
            await connection.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Doesn't wait, because the plugin may not be reading. If this fails, the connection
            // closes, which also cancels the request.
            _ = connection.WriteAsync(new Cancel { Id = request.Id }, CancellationToken.None);
            throw;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // A failed write closes the connection. The reading side sees it, then gives the
            // error, so the next request can't use this connection.
            return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (pending)
            {
                pending.Remove(request.Id);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await connection.DisposeAsync().ConfigureAwait(false);
        await pipe.DisposeAsync().ConfigureAwait(false);
    }

    private static Response Lost(long id) => Response.Failure(
        id, ErrorCode.ConnectionLost, "The connection to AutoCAD was lost. The request may still have run.");

    // An invalid message closes the connection. It could be an answer, and its request would
    // wait for it until its time limit.
    private async Task ReadAllAsync()
    {
        while (true)
        {
            switch (await connection.ReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                case null:
                    return;
                case Response response:
                    Complete(response);
                    break;
                case ProgressMessage message:
                    Report(message);
                    break;
                case var other:
                    throw new InvalidDataException($"Unexpected {other.GetType().Name}.");
            }
        }
    }

    private void Complete(Response response)
    {
        TaskCompletionSource<Response> answer;
        lock (pending)
        {
            // It may have been cancelled, or have reached its time limit.
            if (!pending.Remove(response.Id, out var request))
            {
                return;
            }

            answer = request.Answer;
        }

        answer.SetResult(response);
    }

    private void Report(ProgressMessage message)
    {
        IProgress<Progress>? progress;
        lock (pending)
        {
            progress = pending.TryGetValue(message.Id, out var request) ? request.Progress : null;
        }

        progress?.Report(message.Progress);
    }
}
