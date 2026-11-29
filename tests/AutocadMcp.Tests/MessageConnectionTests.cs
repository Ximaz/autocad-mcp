using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

public class MessageConnectionTests
{
    // Without a limit, a locking bug would make these tests wait forever.
    private const int LimitMs = 10_000;

    [Fact(Timeout = LimitMs)]
    public async Task A_frame_is_a_little_endian_length_then_the_json()
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream();
        await using var connection = new MessageConnection(stream);
        var message = ProgressWithText(300); // Over 255 bytes, so the order of the length's bytes matters.

        await connection.WriteAsync(message, token);

        var json = message.ToJson();
        byte[] expected = [(byte)(json.Length % 256), (byte)(json.Length / 256), 0, 0, .. json];
        Assert.Equal(expected, stream.ToArray());
    }

    [Fact(Timeout = LimitMs)]
    public async Task Reads_frames_that_arrive_one_byte_at_a_time()
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream { MaxRead = 1 };
        await using var connection = new MessageConnection(stream);
        Message[] messages = [new Cancel { Id = 1 }, ProgressWithText(300), new Cancel { Id = 2 }];
        foreach (var message in messages)
        {
            await connection.WriteAsync(message, token);
        }

        stream.Position = 0;

        foreach (var message in messages)
        {
            Assert.Equal(message, await connection.ReadAsync(token));
        }

        Assert.Null(await connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task The_largest_message_is_sent_and_one_more_byte_is_refused()
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream();
        await using var connection = new MessageConnection(stream);
        var largest = MessageConnection.MaxPayloadSize - ProgressWithText(0).ToJson().Length;

        var error = await Assert.ThrowsAsync<ProtocolException>(
            () => connection.WriteAsync(ProgressWithText(largest + 1), token));
        Assert.Equal(ErrorCode.FrameTooLarge, error.Code);
        Assert.Equal(0, stream.Length);

        // The connection still works.
        await connection.WriteAsync(ProgressWithText(largest), token);
        stream.Position = 0;
        Assert.Equal(ProgressWithText(largest), await connection.ReadAsync(token));
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(0u)]
    [InlineData(MessageConnection.MaxPayloadSize + 1u)]
    [InlineData(uint.MaxValue)]
    public async Task An_invalid_length_closes_the_connection_without_allocating(uint length)
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream(Frame(length, "{}"));
        await using var connection = new MessageConnection(stream);

        // This stream never waits, so the whole read runs on this thread.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var read = connection.ReadAsync(token);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(read.IsCompleted);
        await Assert.ThrowsAsync<InvalidDataException>(() => read);
        Assert.InRange(allocated, 0, 1024 * 1024);
        Assert.True(stream.IsClosed);
    }

    [Theory(Timeout = LimitMs)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(10)]
    public async Task Losing_the_connection_inside_a_frame_is_an_error(int bytesReceived)
    {
        var token = TestContext.Current.CancellationToken;
        var json = Encoding.UTF8.GetString(new Cancel { Id = 1 }.ToJson());
        await using var stream = new FakeStream(Frame((uint)json.Length, json)[..bytesReceived]);
        await using var connection = new MessageConnection(stream);

        await Assert.ThrowsAsync<EndOfStreamException>(() => connection.ReadAsync(token));
        Assert.True(stream.IsClosed);
    }

    [Fact(Timeout = LimitMs)]
    public async Task An_invalid_message_does_not_affect_the_next_one()
    {
        var token = TestContext.Current.CancellationToken;
        var json = Encoding.UTF8.GetString(new Cancel { Id = 1 }.ToJson());
        await using var stream = new FakeStream([.. Frame(2, "{}"), .. Frame((uint)json.Length, json)]);
        await using var connection = new MessageConnection(stream);

        await Assert.ThrowsAsync<JsonException>(() => connection.ReadAsync(token));
        Assert.Equal(new Cancel { Id = 1 }, await connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Parallel_writes_all_arrive_intact()
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream { WriteInPieces = true };
        await using var connection = new MessageConnection(stream);
        var ids = Enumerable.Range(0, 1000).Select(i => (long)i).ToArray();

        await Task.WhenAll(ids.Select(id => Task.Run(() => connection.WriteAsync(new Cancel { Id = id }, token), token)));

        stream.Position = 0;
        var received = new List<long>();
        while (await connection.ReadAsync(token) is { } message)
        {
            received.Add(Assert.IsType<Cancel>(message).Id);
        }

        Assert.Equal(ids, received.Order());
    }

    [Fact(Timeout = LimitMs)]
    public async Task Cancelling_a_started_write_still_sends_the_whole_frame()
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream { WriteInPieces = true, PauseInsideWrite = new TaskCompletionSource() };
        await using var connection = new MessageConnection(stream);
        using var cancel = new CancellationTokenSource();

        var first = connection.WriteAsync(new Cancel { Id = 1 }, cancel.Token);
        await stream.Paused.Task.WaitAsync(token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        // The next write waits for the end of the first one.
        var second = connection.WriteAsync(new Cancel { Id = 2 }, token);
        Assert.False(second.IsCompleted);
        stream.PauseInsideWrite.SetResult();
        await second;

        stream.Position = 0;
        Assert.Equal(new Cancel { Id = 1 }, await connection.ReadAsync(token));
        Assert.Equal(new Cancel { Id = 2 }, await connection.ReadAsync(token));
        Assert.Null(await connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_write_cancelled_while_waiting_its_turn_sends_nothing()
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream { WriteInPieces = true, PauseInsideWrite = new TaskCompletionSource() };
        await using var connection = new MessageConnection(stream);
        using var cancel = new CancellationTokenSource();

        var first = connection.WriteAsync(new Cancel { Id = 1 }, token);
        await stream.Paused.Task.WaitAsync(token);
        var second = connection.WriteAsync(new Cancel { Id = 2 }, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        stream.PauseInsideWrite.SetResult();
        await first;
        await connection.WriteAsync(new Cancel { Id = 3 }, token);

        stream.Position = 0;
        Assert.Equal(new Cancel { Id = 1 }, await connection.ReadAsync(token));
        Assert.Equal(new Cancel { Id = 3 }, await connection.ReadAsync(token));
        Assert.Null(await connection.ReadAsync(token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task A_failed_write_closes_the_connection_and_frees_the_next_one()
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream { WriteInPieces = true, FailInsideWrite = true };
        await using var connection = new MessageConnection(stream);

        await Assert.ThrowsAsync<IOException>(() => connection.WriteAsync(new Cancel { Id = 1 }, token));
        Assert.True(stream.IsClosed);

        // Not stuck behind the failed write.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.WriteAsync(new Cancel { Id = 2 }, token));
    }

    [Fact(Timeout = LimitMs)]
    public async Task Cancelling_a_read_closes_the_connection()
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new FakeStream(Frame(20, "{")) { WaitAtEnd = true };
        await using var connection = new MessageConnection(stream);
        using var cancel = new CancellationTokenSource();

        var read = connection.ReadAsync(cancel.Token);
        Assert.False(read.IsCompleted);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.True(stream.IsClosed);
    }

    private static ProgressMessage ProgressWithText(int length) =>
        new() { Id = 1, Progress = new Progress { Done = 1, Total = 2, Message = new string('a', length) } };

    private static byte[] Frame(uint length, string json)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, length);
        return [.. header, .. Encoding.UTF8.GetBytes(json)];
    }

    /// <summary>A stream in memory that can behave like a slow or broken pipe.</summary>
    private sealed class FakeStream : MemoryStream
    {
        public FakeStream()
        {
        }

        public FakeStream(byte[] received)
            : base(received)
        {
        }

        public int MaxRead { get; init; } = int.MaxValue;
        public bool WaitAtEnd { get; init; }
        public bool WriteInPieces { get; init; }
        public bool FailInsideWrite { get; init; }
        public TaskCompletionSource? PauseInsideWrite { get; init; }
        public TaskCompletionSource Paused { get; } = new();
        public bool IsClosed => !CanRead;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer[..Math.Min(MaxRead, buffer.Length)], cancellationToken);
            if (read == 0 && WaitAtEnd)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return read;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!WriteInPieces)
            {
                await base.WriteAsync(buffer, cancellationToken);
                return;
            }

            // Without the lock, other writes would get in between these pieces.
            for (var i = 0; i < buffer.Length; i += 5)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Write(buffer.Span[i..Math.Min(i + 5, buffer.Length)]);
                if (FailInsideWrite)
                {
                    throw new IOException("Broken pipe");
                }

                if (PauseInsideWrite is not null)
                {
                    Paused.TrySetResult();
                    await PauseInsideWrite.Task.WaitAsync(cancellationToken);
                }

                await Task.Yield();
            }
        }
    }
}
