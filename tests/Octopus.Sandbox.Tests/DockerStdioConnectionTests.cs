using System.Text;
using Octopus.Sandbox.Providers.Docker;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class DockerStdioConnectionTests
{
    [Fact]
    public async Task ReadLoopAsync_DemultiplexesStdoutAndStderr_AcrossArbitraryChunkBoundaries()
    {
        var frame1 = BuildFrame(streamType: 1, "{\"jsonrpc\":\"2.0\",\"id\":1}\n");
        var frame2 = BuildFrame(streamType: 2, "warning: sandbox stderr\n");
        var frame3 = BuildFrame(streamType: 1, "{\"jsonrpc\":\"2.0\",\"id\":2}\n");

        var combined = new byte[frame1.Length + frame2.Length + frame3.Length];
        Buffer.BlockCopy(frame1, 0, combined, 0, frame1.Length);
        Buffer.BlockCopy(frame2, 0, combined, frame1.Length, frame2.Length);
        Buffer.BlockCopy(frame3, 0, combined, frame1.Length + frame2.Length, frame3.Length);

        // Wrap in a trickle stream returning at most 3 bytes per ReadAsync to test frame reassembly.
        using var duplex = new TrickleDuplexStream(combined, maxChunkSize: 3);
        await using var conn = new DockerStdioConnection(
            client: null,
            ownsClient: false,
            execId: "",
            new DockerHijackedStream(duplex));

        await conn.WriteStdinAsync(Encoding.UTF8.GetBytes("{\"method\":\"initialize\"}\n"));

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        await conn.ReadLoopAsync(
            chunk => stdout.Append(Encoding.UTF8.GetString(chunk.Span)),
            chunk => stderr.Append(Encoding.UTF8.GetString(chunk.Span)));

        Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":1}\n{\"jsonrpc\":\"2.0\",\"id\":2}\n", stdout.ToString());
        Assert.Equal("warning: sandbox stderr\n", stderr.ToString());
        Assert.Equal("{\"method\":\"initialize\"}\n", Encoding.UTF8.GetString(duplex.WrittenBytes));
    }

    private static byte[] BuildFrame(byte streamType, string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var frame = new byte[8 + payload.Length];
        frame[0] = streamType;
        frame[4] = (byte)((payload.Length >> 24) & 0xFF);
        frame[5] = (byte)((payload.Length >> 16) & 0xFF);
        frame[6] = (byte)((payload.Length >> 8) & 0xFF);
        frame[7] = (byte)(payload.Length & 0xFF);
        Buffer.BlockCopy(payload, 0, frame, 8, payload.Length);
        return frame;
    }

    private sealed class TrickleDuplexStream(byte[] incoming, int maxChunkSize) : Stream
    {
        private int _pos;
        private readonly MemoryStream _written = new();

        public byte[] WrittenBytes => _written.ToArray();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => incoming.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= incoming.Length) return 0;
            var n = Math.Min(Math.Min(count, maxChunkSize), incoming.Length - _pos);
            Buffer.BlockCopy(incoming, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= incoming.Length) return ValueTask.FromResult(0);
            var n = Math.Min(Math.Min(buffer.Length, maxChunkSize), incoming.Length - _pos);
            incoming.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return ValueTask.FromResult(n);
        }

        public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _written.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
