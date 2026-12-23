using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SiemensMCPServer.Mcp
{
    // Observe EOF at the actual pipe, before the SDK finishes queued requests.
    // Never read stdin from a second consumer or abort/replay a native call.
    internal sealed class NativeInputStream : Stream
    {
        public const int MaxLineBytes = 24 * 1024 * 1024;
        private readonly Stream inner;
        private readonly Action ended;
        private readonly int maxLineBytes;
        private int notified;
        private int currentLineBytes;

        public NativeInputStream(Stream inner, Action ended, int maxLineBytes = MaxLineBytes)
        {
            this.inner = inner;
            this.ended = ended;
            this.maxLineBytes = maxLineBytes;
        }

        private int Observed(byte[] buffer, int offset, int count, int requested)
        {
            if (requested > 0 && count == 0 && Interlocked.Exchange(ref notified, 1) == 0) ended();
            for (int i = 0; i < count; i++)
            {
                if (buffer[offset + i] == (byte)'\n') currentLineBytes = 0;
                else if (++currentLineBytes > maxLineBytes)
                    throw new InvalidDataException("MCP stdio request frame exceeds the " + (maxLineBytes / (1024 * 1024)) + " MiB native line limit.");
            }
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Observed(buffer, offset, inner.Read(buffer, offset, count), count);
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Observed(buffer, offset, await inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false), count);
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override void Flush() => throw new NotSupportedException();
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
