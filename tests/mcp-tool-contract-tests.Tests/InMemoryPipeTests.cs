using System.Text;

namespace McpToolContractTests.Tests;

public sealed class InMemoryPipeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Read_ZeroLengthBuffer_ReturnsZeroWithoutConsuming()
    {
        using var pipe = new InMemoryPipe();
        Write(pipe, "abc");

        var empty = await pipe.ReadAsync(Memory<byte>.Empty).AsTask().WaitAsync(Timeout);
        var buffer = new byte[3];
        var read = await pipe.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(Timeout);

        Assert.Equal(0, empty);
        Assert.Equal(3, read);
        Assert.Equal("abc", Encoding.ASCII.GetString(buffer));
    }

    [Fact]
    public async Task Read_SmallerBufferThanChunk_ReturnsRemainderOnNextRead()
    {
        using var pipe = new InMemoryPipe();
        var data = Enumerable.Range(0, 10).Select(i => (byte)i).ToArray();
        pipe.Write(data, 0, data.Length);

        var received = new List<byte>();
        var counts = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            var buffer = new byte[4];
            var n = await pipe.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(Timeout);
            counts.Add(n);
            received.AddRange(buffer.AsSpan(0, n).ToArray());
        }

        Assert.Equal([4, 4, 2], counts);
        Assert.Equal(data, received);
    }

    [Fact]
    public async Task Read_SpansMultipleChunks_NeverReturnsMoreThanBuffer()
    {
        using var pipe = new InMemoryPipe();
        Write(pipe, "ab");
        Write(pipe, "cdef");
        Write(pipe, "g");
        pipe.Complete();

        var received = new StringBuilder();
        var buffer = new byte[3];
        while (true)
        {
            var n = await pipe.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(Timeout);
            if (n == 0)
            {
                break;
            }

            Assert.InRange(n, 1, buffer.Length);
            received.Append(Encoding.ASCII.GetString(buffer, 0, n));
        }

        Assert.Equal("abcdefg", received.ToString());
    }

    [Fact]
    public async Task Read_BlocksUntilWrite()
    {
        using var pipe = new InMemoryPipe();
        var buffer = new byte[1];

        var read = pipe.ReadAsync(buffer.AsMemory()).AsTask();
        await Task.Delay(50);
        Assert.False(read.IsCompleted);

        pipe.Write([7], 0, 1);
        var n = await read.WaitAsync(Timeout);

        Assert.Equal(1, n);
        Assert.Equal(7, buffer[0]);
    }

    [Fact]
    public async Task Read_Cancellation_ThrowsOperationCanceledAndPipeStaysUsable()
    {
        using var pipe = new InMemoryPipe();
        using var cts = new CancellationTokenSource();
        var buffer = new byte[1];

        var pending = pipe.ReadAsync(buffer.AsMemory(), cts.Token).AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));

        Write(pipe, "x");
        var n = await pipe.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(Timeout);

        Assert.Equal(1, n);
        Assert.Equal((byte)'x', buffer[0]);
    }

    [Fact]
    public async Task Complete_WakesPendingReader_WithZero()
    {
        using var pipe = new InMemoryPipe();
        var buffer = new byte[1];

        var pending = pipe.ReadAsync(buffer.AsMemory()).AsTask();
        await Task.Delay(50);
        pipe.Complete();

        Assert.Equal(0, await pending.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Complete_BufferedDataIsStillReadableBeforeEof()
    {
        using var pipe = new InMemoryPipe();
        Write(pipe, "ab");
        pipe.Complete();

        var buffer = new byte[2];
        var n = await pipe.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(Timeout);
        var eof = await pipe.ReadAsync(new byte[1].AsMemory()).AsTask().WaitAsync(Timeout);

        Assert.Equal(2, n);
        Assert.Equal("ab", Encoding.ASCII.GetString(buffer));
        Assert.Equal(0, eof);
    }

    [Fact]
    public async Task Write_AfterComplete_ThrowsIOException()
    {
        using var pipe = new InMemoryPipe();
        pipe.Complete();
        var data = new byte[] { 1 };

        Assert.Throws<IOException>(() => pipe.Write(data, 0, data.Length));
        await Assert.ThrowsAsync<IOException>(async () => await pipe.WriteAsync(data.AsMemory()));
    }

    [Fact]
    public async Task Write_ZeroLength_DoesNotProduceAChunk()
    {
        using var pipe = new InMemoryPipe();
        pipe.Write([], 0, 0);
        await pipe.WriteAsync(ReadOnlyMemory<byte>.Empty);
        pipe.Complete();

        var n = await pipe.ReadAsync(new byte[1].AsMemory()).AsTask().WaitAsync(Timeout);

        Assert.Equal(0, n);
    }

    [Fact]
    public async Task Write_DoesNotAliasCallerBuffer()
    {
        using var pipe = new InMemoryPipe();
        var source = new byte[] { 1, 2, 3 };
        pipe.Write(source, 0, source.Length);
        source[0] = 9;

        var asyncSource = new byte[] { 4, 5, 6 };
        await pipe.WriteAsync(asyncSource.AsMemory());
        asyncSource[0] = 9;
        pipe.Complete();

        var received = new List<byte>();
        var buffer = new byte[16];
        while (true)
        {
            var n = await pipe.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(Timeout);
            if (n == 0)
            {
                break;
            }

            received.AddRange(buffer.AsSpan(0, n).ToArray());
        }

        Assert.Equal([1, 2, 3, 4, 5, 6], received);
    }

    [Fact]
    public async Task Dispose_CompletesThePipe()
    {
        var pipe = new InMemoryPipe();
        pipe.Dispose();

        var n = await pipe.ReadAsync(new byte[1].AsMemory()).AsTask().WaitAsync(Timeout);

        Assert.Equal(0, n);
    }

    [Fact]
    public async Task ConcurrentWriters_AllBytesArrive()
    {
        const int writers = 8;
        const int writesPerWriter = 1000;
        const int blockSize = 16;

        using var pipe = new InMemoryPipe();
        var tasks = Enumerable.Range(0, writers).Select(tag => Task.Run(() =>
        {
            var block = Enumerable.Repeat((byte)tag, blockSize).ToArray();
            for (var i = 0; i < writesPerWriter; i++)
            {
                pipe.Write(block, 0, block.Length);
            }
        })).ToArray();
        await Task.WhenAll(tasks).WaitAsync(Timeout);
        pipe.Complete();

        var received = new List<byte>();
        var buffer = new byte[777];
        while (true)
        {
            var n = await pipe.ReadAsync(buffer.AsMemory()).AsTask().WaitAsync(Timeout);
            if (n == 0)
            {
                break;
            }

            received.AddRange(buffer.AsSpan(0, n).ToArray());
        }

        Assert.Equal(writers * writesPerWriter * blockSize, received.Count);
        var perWriter = new int[writers];
        for (var offset = 0; offset < received.Count; offset += blockSize)
        {
            var tag = received[offset];
            Assert.InRange(tag, 0, writers - 1);
            for (var j = 1; j < blockSize; j++)
            {
                Assert.Equal(tag, received[offset + j]);
            }

            perWriter[tag]++;
        }

        Assert.All(perWriter, count => Assert.Equal(writesPerWriter, count));
    }

    [Fact]
    public void Seek_Length_Position_AreNotSupported()
    {
        using var pipe = new InMemoryPipe();

        Assert.False(pipe.CanSeek);
        Assert.Throws<NotSupportedException>(() => _ = pipe.Length);
        Assert.Throws<NotSupportedException>(() => _ = pipe.Position);
        Assert.Throws<NotSupportedException>(() => pipe.Position = 0);
        Assert.Throws<NotSupportedException>(() => pipe.Seek(0, SeekOrigin.Begin));
    }

    private static void Write(InMemoryPipe pipe, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        pipe.Write(bytes, 0, bytes.Length);
    }
}
