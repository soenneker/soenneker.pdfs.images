using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Runtime.InteropServices;

namespace Soenneker.Pdfs.Images.Internal;

/// <summary>Independent inflater positioned at a PNG pass so the decoder can assemble final rows in order.</summary>
internal sealed class PngPass : IDisposable
{
    private readonly ZLibStream _inflater;
    private Memory<byte> _current;
    private Memory<byte> _previous;
    public int X { get; }
    public int Y { get; }
    public int Dx { get; }
    public int Dy { get; }
    public long Length { get; }
    public uint A = 1;
    public uint B;

    public PngPass(PageBuffers buffers, ReadOnlyMemory<byte> compressed, int x, int y, int dx, int dy, int columns, int rows, int bitsPerPixel)
    {
        X = x;
        Y = y;
        Dx = dx;
        Dy = dy;
        int rowBytes = checked((int)(((long)columns * bitsPerPixel + 7) / 8));
        Length = ((long)rowBytes + 1) * rows;
        _current = buffers.Rent(rowBytes).AsMemory(0, rowBytes);
        _previous = buffers.Rent(rowBytes).AsMemory(0, rowBytes);
        _current.Span.Clear(); // Becomes the prior row on the first swap.
        _inflater = Open(compressed);
    }

    internal static ZLibStream Open(ReadOnlyMemory<byte> compressed)
    {
        if (!MemoryMarshal.TryGetArray(compressed, out ArraySegment<byte> buffer))
            throw new InvalidOperationException("Expected array-backed PNG data.");
        return new ZLibStream(new MemoryStream(buffer.Array!, buffer.Offset, buffer.Count, false), CompressionMode.Decompress);
    }

    public void SkipPrefix(long remaining, Span<byte> scratch, CancellationToken token)
    {
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(remaining, scratch.Length);
            ReadExactly(scratch[..count]);
            remaining -= count;
        }
    }

    public ReadOnlySpan<byte> ReadRow(int stride)
    {
        (_current, _previous) = (_previous, _current);
        int filter = _inflater.ReadByte();
        if (filter is < 0 or > 4)
            throw new InvalidDataException("Invalid or missing PNG row filter.");
        ReadExactly(_current.Span);
        A = (A + (uint)filter) % 65521;
        B = (B + A) % 65521;
        PngDecoder.UpdateAdler(_current.Span, ref A, ref B);
        PngDecoder.Unfilter(_current.Span, _previous.Span, stride, filter);
        return _current.Span;
    }

    public void CheckEnd()
    {
        if (_inflater.ReadByte() != -1)
            throw new InvalidDataException("PNG contains excess pixel data.");
    }

    private void ReadExactly(Span<byte> buffer)
    {
        try { _inflater.ReadExactly(buffer); }
        catch (EndOfStreamException e) { throw new InvalidDataException("Truncated PNG scanline.", e); }
    }

    public void Dispose() => _inflater.Dispose();
}
