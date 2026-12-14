using System;
using System.Buffers;
using System.IO;

namespace Soenneker.Pdfs.Images.Internal;

/// <summary>Collects zlib output without reallocating previously written bytes.</summary>
internal sealed class CompressedImageStream(PageBuffers buffers) : Stream
{
    private const int MaxBlockSize = 65536;
    private CompressedBlock? _first;
    private CompressedBlock? _last;
    private int _used;

    public ReadOnlySequence<byte> Written => _first is null
        ? ReadOnlySequence<byte>.Empty
        : new ReadOnlySequence<byte>(_first, 0, _last!, _used);

    public override void Write(ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            if (_last is null)
                _first = _last = new CompressedBlock(buffers, Math.Clamp(source.Length, 256, MaxBlockSize));
            else if (_used == _last.Bytes.Length)
            {
                int capacity = Math.Clamp(source.Length, Math.Min(MaxBlockSize, 2 * _used), MaxBlockSize);
                _last = _last.Append(buffers, capacity);
                _used = 0;
            }
            int count = Math.Min(source.Length, _last.Bytes.Length - _used);
            source[..count].CopyTo(_last.Bytes.AsSpan(_used));
            source = source[count..];
            _used += count;
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Flush() { }
    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => Written.Length;
    public override long Position { get => Length; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
