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
    private byte[] _current;
    private byte[] _previous;
    public int X { get; }
    public int Y { get; }
    public int Dx { get; }
    public int Dy { get; }
    public long Length { get; }
    public uint A = 1;
    public uint B;

    public PngPass(ReadOnlyMemory<byte> compressed, int x, int y, int dx, int dy, int columns, int rows, int bitsPerPixel)
    {
        X = x;
        Y = y;
        Dx = dx;
        Dy = dy;
        int rowBytes = checked((int)(((long)columns * bitsPerPixel + 7) / 8));
        Length = ((long)rowBytes + 1) * rows;
        _current = new byte[rowBytes];
        _previous = new byte[rowBytes];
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

    public byte[] ReadRow(int stride)
    {
        (_current, _previous) = (_previous, _current);
        int filter = _inflater.ReadByte();
        if (filter is < 0 or > 4)
            throw new InvalidDataException("Invalid or missing PNG row filter.");
        ReadExactly(_current);
        A = (A + (uint)filter) % 65521;
        B = (B + A) % 65521;
        PngDecoder.UpdateAdler(_current, ref A, ref B);
        PngDecoder.Unfilter(_current, _previous, stride, filter);
        return _current;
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
