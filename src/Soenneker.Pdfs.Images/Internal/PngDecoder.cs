using System;
using System.Buffers.Binary;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Runtime.InteropServices;
using System.Numerics;

namespace Soenneker.Pdfs.Images.Internal;

internal sealed class PngDecoder
{
    internal static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();
    private int _width, _height, _depth, _type, _channels;
    private bool _interlaced;
    private byte[]? _palette, _transparency;

    public static PdfImage Read(ReadOnlyMemory<byte> data, int maxPixels, double dpi, CancellationToken token) =>
        new PngDecoder().Parse(data[8..], maxPixels, dpi, token);

    private PdfImage Parse(ReadOnlyMemory<byte> data, int maxPixels, double dpi, CancellationToken token)
    {
        ReadOnlySpan<byte> chunks = data.Span;
        int firstData = 0, dataLength = 0, dataChunks = 0;
        bool sawData = false, dataEnded = false;
        while (chunks.Length >= 12)
        {
            token.ThrowIfCancellationRequested();
            int length = BinaryPrimitives.ReadInt32BigEndian(chunks);
            if (length < 0 || length > chunks.Length - 12)
                throw new InvalidDataException("Invalid PNG chunk length.");
            ReadOnlySpan<byte> name = chunks.Slice(4, 4);
            ReadOnlySpan<byte> chunk = chunks.Slice(8, length);
            if (Crc32(chunks.Slice(4, length + 4)) != BinaryPrimitives.ReadUInt32BigEndian(chunks[(8 + length)..]))
                throw new InvalidDataException("Invalid PNG chunk checksum.");
            chunks = chunks[(length + 12)..];

            if (name.SequenceEqual("IHDR"u8))
            {
                if (_width != 0 || length != 13)
                    throw new InvalidDataException("Invalid PNG header.");
                _width = BinaryPrimitives.ReadInt32BigEndian(chunk);
                _height = BinaryPrimitives.ReadInt32BigEndian(chunk[4..]);
                ImageLimits.CheckDimensions(_width, _height, maxPixels, dpi);
                _depth = chunk[8];
                _type = chunk[9];
                _channels = _type switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
                if (_channels == 0 || _depth is not (1 or 2 or 4 or 8 or 16) || (_type == 3 && _depth == 16) ||
                    (_type is 2 or 4 or 6 && _depth < 8) || chunk[10] != 0 || chunk[11] != 0 || chunk[12] > 1)
                    throw new InvalidDataException("Unsupported PNG header.");
                _interlaced = chunk[12] == 1;
            }
            else if (_width == 0)
                throw new InvalidDataException("PNG must start with IHDR.");
            else if (name.SequenceEqual("IDAT"u8))
            {
                if (dataEnded || (_type == 3 && _palette is null))
                    throw new InvalidDataException("Invalid PNG image data order.");
                sawData = true;
                if (dataChunks++ == 0)
                    firstData = data.Length - chunks.Length - length - 4;
                dataLength += length;
            }
            else
            {
                dataEnded |= sawData;
                if (name.SequenceEqual("PLTE"u8))
                {
                    if (sawData || _palette is not null || _transparency is not null || _type is 0 or 4 ||
                        length is 0 or > 768 || length % 3 != 0 || (_type == 3 && length / 3 > 1 << _depth))
                        throw new InvalidDataException("Invalid PNG palette.");
                    _palette = chunk.ToArray();
                }
                else if (name.SequenceEqual("tRNS"u8))
                {
                    if (sawData || _transparency is not null || !(_type switch
                    {
                        0 => length == 2,
                        2 => length == 6,
                        3 => _palette is not null && length > 0 && length <= _palette.Length / 3,
                        _ => false
                    }))
                        throw new InvalidDataException("Invalid PNG transparency.");
                    _transparency = chunk.ToArray();
                }
                else if (name.SequenceEqual("IEND"u8))
                {
                    if (!sawData || length != 0 || !chunks.IsEmpty)
                        throw new InvalidDataException("Invalid PNG end chunk.");
                    ReadOnlyMemory<byte> compressed = dataChunks == 1
                        ? data.Slice(firstData, dataLength)
                        : JoinDataChunks(data.Span[(firstData - 8)..], dataLength);
                    if (!_interlaced && _type is 0 or 2 && _depth >= 8 && _transparency is null)
                        return EmbedOpaque(compressed, token);
                    return Decode(compressed, token);
                }
                else if (name.SequenceEqual("acTL"u8) || (name[0] & 32) == 0)
                    throw new InvalidDataException("Animated PNG or unsupported critical chunk.");
            }
        }
        throw new InvalidDataException("Missing PNG end chunk.");
    }

    private static byte[] JoinDataChunks(ReadOnlySpan<byte> chunks, int length)
    {
        byte[] result = GC.AllocateUninitializedArray<byte>(length);
        int offset = 0;
        while (offset < length)
        {
            int count = BinaryPrimitives.ReadInt32BigEndian(chunks);
            chunks.Slice(8, count).CopyTo(result.AsSpan(offset));
            offset += count;
            chunks = chunks[(count + 12)..];
        }
        return result;
    }

    private PdfImage EmbedOpaque(ReadOnlyMemory<byte> compressed, CancellationToken token)
    {
        // PDF's PNG predictor accepts the original filtered scanlines. Validate before embedding.
        using var inflater = PngPass.Open(compressed);
        int length = checked(1 + _width * _channels * (_depth / 8));
        byte[] row = GC.AllocateUninitializedArray<byte>(length);
        uint a = 1, b = 0;
        for (int y = 0; y < _height; y++)
        {
            token.ThrowIfCancellationRequested();
            try { inflater.ReadExactly(row); }
            catch (EndOfStreamException e) { throw new InvalidDataException("Truncated PNG scanline.", e); }
            if (row[0] > 4) throw new InvalidDataException("Invalid PNG row filter.");
            UpdateAdler(row, ref a, ref b);
        }
        if (inflater.ReadByte() != -1) throw new InvalidDataException("PNG contains excess pixel data.");
        CheckChecksum(compressed.Span, a, b);
        string space = _type == 0 ? "/DeviceGray" : "/DeviceRGB";
        string predictor = $"/DecodeParms << /Predictor 15 /Columns {_width} /Colors {_channels} /BitsPerComponent {_depth} >>";
        return new PdfImage(_width, _height, $"/ColorSpace {space} /BitsPerComponent {_depth} /Filter /FlateDecode {predictor}", new ReadOnlySequence<byte>(compressed));
    }

    private static void CheckChecksum(ReadOnlySpan<byte> compressed, long a, long b)
    {
        if (compressed.Length < 6 || BinaryPrimitives.ReadUInt32BigEndian(compressed[^4..]) != ((b << 16) | a))
            throw new InvalidDataException("Invalid or missing PNG zlib checksum.");
    }

    private PdfImage Decode(ReadOnlyMemory<byte> compressed, CancellationToken token)
    {
        int components = _type is 0 or 4 ? 1 : 3;
        int sampleBytes = _depth == 16 ? 2 : 1;
        int pixelBytes = components * sampleBytes;
        byte[] color = new byte[checked(_width * pixelBytes)];
        byte[]? alpha = _type is 4 or 6 || _transparency is not null ? new byte[checked(_width * sampleBytes)] : null;
        using var colorOutput = new CompressedImageStream();
        using var alphaOutput = alpha is null ? null : new CompressedImageStream();
        using var colorEncoder = new ZLibStream(colorOutput, CompressionLevel.Fastest, true);
        using var alphaEncoder = alphaOutput is null ? null : new ZLibStream(alphaOutput, CompressionLevel.Fastest, true);
        ReadOnlySpan<(int X, int Y, int Dx, int Dy)> layout = _interlaced
            ? [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
            : [(0, 0, 1, 1)];
        var passes = new PngPass[layout.Length];
        int count = 0;
        int stride = Math.Max(1, _channels * _depth / 8);
        try
        {
            Span<byte> scratch = stackalloc byte[8192];
            long offset = 0;
            foreach (var (x, y, dx, dy) in layout)
            {
                if (x >= _width || y >= _height) continue;
                int columns = 1 + (_width - x - 1) / dx;
                int rows = 1 + (_height - y - 1) / dy;
                var pass = new PngPass(compressed, x, y, dx, dy, columns, rows, _channels * _depth);
                passes[count++] = pass;
                pass.SkipPrefix(offset, scratch, token);
                offset += pass.Length;
            }

            for (int y = 0; y < _height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < count; i++)
                {
                    PngPass pass = passes[i];
                    if (y >= pass.Y && (y - pass.Y) % pass.Dy == 0)
                        CopyRow(pass.ReadRow(stride), color, alpha, pass.X, pass.Dx, components, sampleBytes);
                }
                colorEncoder.Write(color);
                alphaEncoder?.Write(alpha!);
            }
            passes[count - 1].CheckEnd();

            // Adler-32 concatenation in file order, independent of the order we consumed the rows.
            long a = 1, b = 0;
            for (int i = 0; i < count; i++)
            {
                PngPass pass = passes[i];
                b = (b + pass.B + (a + 65520) % 65521 * (pass.Length % 65521)) % 65521;
                a = (a + pass.A + 65520) % 65521;
            }
            CheckChecksum(compressed.Span, a, b);
        }
        finally
        {
            for (int i = 0; i < count; i++)
                passes[i].Dispose();
        }

        // Finish the zlib streams before handing their payloads to the PDF writer.
        colorEncoder.Dispose();
        alphaEncoder?.Dispose();
        string space = components == 1 ? "/DeviceGray" : "/DeviceRGB";
        return new PdfImage(_width, _height, $"/ColorSpace {space} /BitsPerComponent {sampleBytes * 8} /Filter /FlateDecode",
            colorOutput.Written, alphaOutput?.Written ?? default, AlphaBits: sampleBytes * 8);
    }

    private void CopyRow(byte[] row, byte[] color, byte[]? alpha, int x, int dx, int components, int sampleBytes)
    {
        int pixelBytes = components * sampleBytes;
        if (_type is 4 or 6)
        {
            // Input and PDF samples are both big-endian, including 16-bit samples.
            if (sampleBytes == 1)
                SplitAlpha<byte>(row, color, alpha!, x, dx, components);
            else
                SplitAlpha<ushort>(MemoryMarshal.Cast<byte, ushort>(row), MemoryMarshal.Cast<byte, ushort>(color),
                    MemoryMarshal.Cast<byte, ushort>(alpha!), x, dx, components);
            return;
        }
        if (dx == 1 && _depth >= 8 && _type != 3 && alpha is null)
        {
            row.CopyTo(color, 0);
            return;
        }

        Span<int> samples = stackalloc int[4];
        int sample = 0;
        for (; x < _width; x += dx)
        {
            for (int c = 0; c < _channels; c++, sample++)
                samples[c] = ReadSample(row, sample);
            WritePixel(samples, color.AsSpan(x * pixelBytes, pixelBytes), alpha, x, components);
        }
    }

    private static void SplitAlpha<T>(ReadOnlySpan<T> row, Span<T> color, Span<T> alpha, int x, int dx, int components) where T : unmanaged
    {
        if (components == 1)
        {
            for (int i = 0; i < row.Length; i += 2, x += dx)
            {
                color[x] = row[i];
                alpha[x] = row[i + 1];
            }
            return;
        }

        for (int i = 0; i < row.Length; i += 4, x += dx)
        {
            int target = x * 3;
            color[target] = row[i];
            color[target + 1] = row[i + 1];
            color[target + 2] = row[i + 2];
            alpha[x] = row[i + 3];
        }
    }

    private int ReadSample(byte[] row, int sample)
    {
        if (_depth == 8) return row[sample];
        if (_depth == 16) return BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(sample * 2));
        int perByte = 8 / _depth;
        return (row[sample / perByte] >> (8 - _depth * (1 + sample % perByte))) & ((1 << _depth) - 1);
    }

    private void WritePixel(ReadOnlySpan<int> s, Span<byte> color, byte[]? alpha, int index, int components)
    {
        if (_type == 3)
        {
            int entry = s[0];
            if (entry >= _palette!.Length / 3)
                throw new InvalidDataException("PNG palette index out of range.");
            _palette.AsSpan(entry * 3, 3).CopyTo(color);
            if (alpha is not null)
                alpha[index] = entry < _transparency!.Length ? _transparency[entry] : (byte)255;
            return;
        }

        int max = (1 << _depth) - 1;
        bool transparent = _transparency is not null;
        for (int c = 0; c < components; c++)
        {
            if (_depth == 16)
                BinaryPrimitives.WriteUInt16BigEndian(color[(2 * c)..], (ushort)s[c]);
            else
                color[c] = (byte)(s[c] * 255 / max);
            transparent &= _transparency is not null && s[c] == BinaryPrimitives.ReadUInt16BigEndian(_transparency.AsSpan(c * 2));
        }
        if (alpha is null) return;
        int opacity = transparent ? 0 : max;
        if (_depth == 16)
            BinaryPrimitives.WriteUInt16BigEndian(alpha.AsSpan(2 * index), (ushort)opacity);
        else
            alpha[index] = (byte)(opacity * 255 / max);
    }

    internal static void Unfilter(byte[] row, byte[] prior, int stride, int filter)
    {
        if (filter == 0) return;
        if (filter == 1)
        {
            for (int i = stride; i < row.Length; i++)
                row[i] = unchecked((byte)(row[i] + row[i - stride]));
            return;
        }
        if (filter == 2)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated)
            {
                for (; i <= row.Length - Vector<byte>.Count; i += Vector<byte>.Count)
                    (new Vector<byte>(row, i) + new Vector<byte>(prior, i)).CopyTo(row, i);
            }
            for (; i < row.Length; i++)
                row[i] = unchecked((byte)(row[i] + prior[i]));
            return;
        }
        for (int i = 0; i < row.Length; i++)
        {
            int left = i < stride ? 0 : row[i - stride];
            int up = prior[i];
            int upperLeft = i < stride ? 0 : prior[i - stride];
            int predictor = filter == 3 ? (left + up) / 2 : Paeth(left, up, upperLeft);
            row[i] = unchecked((byte)(row[i] + predictor));
        }
    }

    private static int Paeth(int left, int up, int upperLeft)
    {
        int estimate = left + up - upperLeft;
        int a = Math.Abs(estimate - left), b = Math.Abs(estimate - up), c = Math.Abs(estimate - upperLeft);
        return a <= b && a <= c ? left : b <= c ? up : upperLeft;
    }

    internal static void UpdateAdler(ReadOnlySpan<byte> bytes, ref uint a, ref uint b)
    {
        // At most 5552 bytes may be accumulated before reducing a 32-bit Adler sum.
        while (!bytes.IsEmpty)
        {
            int count = Math.Min(5552, bytes.Length);
            foreach (byte value in bytes[..count])
            {
                a += value;
                b += a;
            }
            a %= 65521;
            b %= 65521;
            bytes = bytes[count..];
        }
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        // Slicing-by-eight tables advance each input byte by its distance from the end of the block.
        while (data.Length >= 8)
        {
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            crc = CrcTable[1792 + (byte)low] ^ CrcTable[1536 + (byte)(low >> 8)] ^
                  CrcTable[1280 + (byte)(low >> 16)] ^ CrcTable[1024 + (low >> 24)] ^
                  CrcTable[768 + data[4]] ^ CrcTable[512 + data[5]] ^ CrcTable[256 + data[6]] ^ CrcTable[data[7]];
            data = data[8..];
        }
        foreach (byte value in data)
            crc = CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
            table[i] = crc;
        }
        for (int i = 256; i < table.Length; i++)
        {
            uint previous = table[i - 256];
            table[i] = table[(byte)previous] ^ (previous >> 8);
        }
        return table;
    }
}
