using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Write-only stream that forwards every write to the original response body while copying
    /// up to a fixed number of bytes into memory. Exceeding the cap discards the copy and marks overflow.
    /// </summary>
    internal sealed class ResponseCaptureStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _maxBytes;
        private MemoryStream? _buffer = new MemoryStream();

        public ResponseCaptureStream(Stream inner, int maxBytes)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _maxBytes = maxBytes;
        }

        /// <summary>Gets a value indicating whether the response exceeded the capture cap.</summary>
        public bool Overflowed => _buffer is null;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>Returns the captured bytes, or <c>null</c> when the cap was exceeded.</summary>
        public byte[]? GetCapturedBytes() => _buffer?.ToArray();

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            Capture(new ReadOnlySpan<byte>(buffer, offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _inner.Write(buffer);
            Capture(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Capture(buffer.Span);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _buffer?.Dispose();
                _buffer = null;
            }

            base.Dispose(disposing);
        }

        private void Capture(ReadOnlySpan<byte> data)
        {
            if (_buffer is null || data.IsEmpty)
            {
                return;
            }

            if (_buffer.Length + data.Length > _maxBytes)
            {
                _buffer.Dispose();
                _buffer = null;
                return;
            }

            _buffer.Write(data);
        }
    }
}
