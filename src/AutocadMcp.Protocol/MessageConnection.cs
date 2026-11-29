using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace AutocadMcp.Protocol;

/// <summary>
/// Sends and receives messages over a stream. Each one is a frame: its length (4 bytes,
/// little-endian), then its JSON. Several writers can run at once, but only one reader.
/// </summary>
/// <remarks>
/// If a read or a write fails partway, the stream can't be trusted any more, so it is closed.
/// </remarks>
[SuppressMessage("Reliability", "CA2213", Justification = "See writeLock.")]
public sealed class MessageConnection(Stream stream) : IAsyncDisposable
{
    /// <summary>The longest JSON allowed in a frame, in bytes (16 MiB).</summary>
    public const int MaxPayloadSize = 16 * 1024 * 1024;

    private const int HeaderSize = 4;

    // Never disposed: that could leave waiting writers stuck. It has nothing to free,
    // because AvailableWaitHandle isn't used.
    private readonly SemaphoreSlim writeLock = new(1);

    /// <remarks>If this is cancelled, the message may still be sent.</remarks>
    /// <exception cref="ProtocolException">The message is too large. Nothing was written.</exception>
    public async Task WriteAsync(Message message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        var json = message.ToJson();
        if (json.Length > MaxPayloadSize)
        {
            throw new ProtocolException(
                ErrorCode.FrameTooLarge, $"The message has {json.Length} bytes, but the limit is {MaxPayloadSize}.");
        }

        var frame = new byte[HeaderSize + json.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)json.Length);
        json.CopyTo(frame, HeaderSize);

        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        // Half a frame would corrupt everything after it. So once a write starts, cancelling
        // only stops the wait: the write continues, and keeps the lock until it ends.
        await WriteFrameAsync(frame).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <returns>The next message, or null if the other side closed the connection between two frames.</returns>
    /// <exception cref="JsonException">The message is invalid. The connection is still usable.</exception>
    /// <exception cref="InvalidDataException">The length is invalid. The connection is closed.</exception>
    /// <exception cref="EndOfStreamException">The connection was lost in the middle of a frame.</exception>
    /// <exception cref="OperationCanceledException">Part of a frame may be lost, so the connection is closed.</exception>
    public async Task<Message?> ReadAsync(CancellationToken cancellationToken)
    {
        byte[]? json;
        try
        {
            json = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return json is null ? null : Message.FromJson(json);
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();

    private async Task WriteFrameAsync(byte[] frame)
    {
        try
        {
            await stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            writeLock.Release();
        }
    }

    private async Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var header = new byte[HeaderSize];
        var read = await stream.ReadAtLeastAsync(header, HeaderSize, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < HeaderSize)
        {
            throw new EndOfStreamException("The connection was lost in the middle of a frame.");
        }

        // Checked before allocating anything: the other side chooses this number.
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is 0 or > MaxPayloadSize)
        {
            throw new InvalidDataException($"Invalid frame length: {length} bytes (the limit is {MaxPayloadSize}).");
        }

        var json = new byte[length];
        await stream.ReadExactlyAsync(json, cancellationToken).ConfigureAwait(false);
        return json;
    }
}
