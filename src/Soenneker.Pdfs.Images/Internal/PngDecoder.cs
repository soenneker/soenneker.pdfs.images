using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Soenneker.Pdfs.Images.Internal;

internal sealed class PngDecoder
{
    internal static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();
    private int _width, _height, _depth, _type, _channels;
    private bool _interlaced;
    private byte[]? _palette, _transparency;

    public static PdfImage Read(ReadOnlyMemory<byte> data, int maxPixels, double dpi, CancellationToken token) =>
        new PngDecoder().Parse(data.Span[8..], maxPixels, dpi, token);

    private PdfImage Parse(ReadOnlySpan<byte> chunks, int maxPixels, double dpi, CancellationToken token)
    {
        using var compressed = new MemoryStream();
        bool sawData = false, dataEnded = false;
        while (chunks.Length >= 12)
        {
            token.ThrowIfCancellationRequested();
            int length = BinaryPrimitives.ReadInt32BigEndian(chunks);
            if (length < 0 || length > chunks.Length - 12)
                throw new InvalidDataException("Invalid PNG chunk length.");
            ReadOnlySpan<byte> name = chunks.Slice(4, 4);
            ReadOnlySpan<byte> chunk = chunks.Slice(8, length);
            uint crc = uint.MaxValue;
            foreach (byte value in chunks.Slice(4, length + 4))
                crc = CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(chunks[(8 + length)..]))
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
                compressed.Write(chunk);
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
                    compressed.Position = 0;
                    return Decode(compressed, token);
                }
                else if (name.SequenceEqual("acTL"u8) || (name[0] & 32) == 0)
                    throw new InvalidDataException("Animated PNG or unsupported critical chunk.");
            }
        }
        throw new InvalidDataException("Missing PNG end chunk.");
    }

    private PdfImage Decode(MemoryStream compressed, CancellationToken token)
    {
        int components = _type is 0 or 4 ? 1 : 3;
        int sampleBytes = _depth == 16 ? 2 : 1;
        int pixelBytes = components * sampleBytes;
        // Adam7 passes revisit earlier rows. Sequential PNGs only need one decoded row.
        int bufferedPixels = _interlaced ? checked(_width * _height) : _width;
        byte[] color = new byte[checked(bufferedPixels * pixelBytes)];
        byte[]? alpha = _type is 4 or 6 || _transparency is not null ? new byte[checked(bufferedPixels * sampleBytes)] : null;
        using var colorOutput = new MemoryStream();
        using var alphaOutput = alpha is null ? null : new MemoryStream();
        using var colorEncoder = new ZLibStream(colorOutput, CompressionLevel.Fastest, true);
        using var alphaEncoder = alphaOutput is null ? null : new ZLibStream(alphaOutput, CompressionLevel.Fastest, true);
        using var inflater = new ZLibStream(compressed, CompressionMode.Decompress);
        uint adlerA = 1, adlerB = 0;
        ReadOnlySpan<(int X, int Y, int Dx, int Dy)> passes = _interlaced
            ? [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
            : [(0, 0, 1, 1)];
        Span<int> samples = stackalloc int[4];
        foreach (var pass in passes)
        {
            if (pass.X >= _width || pass.Y >= _height)
                continue;
            int columns = 1 + (_width - 1 - pass.X) / pass.Dx;
            int rowBytes = checked((int)(((long)columns * _channels * _depth + 7) / 8));
            int stride = Math.Max(1, _channels * _depth / 8);
            byte[] row = new byte[rowBytes], prior = new byte[rowBytes];
            for (int y = pass.Y; y < _height; y += pass.Dy)
            {
                token.ThrowIfCancellationRequested();
                int filter = inflater.ReadByte();
                if (filter is < 0 or > 4)
                    throw new InvalidDataException("Invalid or missing PNG row filter.");
                try { inflater.ReadExactly(row); }
                catch (EndOfStreamException e) { throw new InvalidDataException("Truncated PNG scanline.", e); }
                adlerA = (adlerA + (uint)filter) % 65521;
                adlerB = (adlerB + adlerA) % 65521;
                UpdateAdler(row, ref adlerA, ref adlerB);
                Unfilter(row, prior, stride, filter);
                int sample = 0;
                for (int x = pass.X; x < _width; x += pass.Dx)
                {
                    for (int c = 0; c < _channels; c++, sample++)
                        samples[c] = ReadSample(row, sample);
                    int index = _interlaced ? y * _width + x : x;
                    WritePixel(samples, color.AsSpan(index * pixelBytes, pixelBytes), alpha, index, components);
                }
                if (!_interlaced)
                {
                    colorEncoder.Write(color);
                    alphaEncoder?.Write(alpha!);
                }
                (row, prior) = (prior, row);
            }
        }

        if (inflater.ReadByte() != -1)
            throw new InvalidDataException("PNG contains excess pixel data.");
        if (compressed.Length < 6 || BinaryPrimitives.ReadUInt32BigEndian(compressed.GetBuffer().AsSpan((int)compressed.Length - 4)) != ((adlerB << 16) | adlerA))
            throw new InvalidDataException("Invalid or missing PNG zlib checksum.");
        if (_interlaced)
        {
            WritePlane(colorEncoder, color, token);
            if (alpha is not null)
                WritePlane(alphaEncoder!, alpha, token);
        }

        // Finish the zlib streams before handing their payloads to the PDF writer.
        colorEncoder.Dispose();
        alphaEncoder?.Dispose();
        string space = components == 1 ? "/DeviceGray" : "/DeviceRGB";
        return new PdfImage(_width, _height, $"/ColorSpace {space} /BitsPerComponent {sampleBytes * 8} /Filter /FlateDecode",
            colorOutput.GetBuffer().AsMemory(0, (int)colorOutput.Length), alphaOutput?.ToArray(), AlphaBits: sampleBytes * 8);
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
        int opacity = _type is 4 or 6 ? s[components] : transparent ? 0 : max;
        if (_depth == 16)
            BinaryPrimitives.WriteUInt16BigEndian(alpha.AsSpan(2 * index), (ushort)opacity);
        else
            alpha[index] = (byte)(opacity * 255 / max);
    }

    private static void Unfilter(byte[] row, byte[] prior, int stride, int filter)
    {
        if (filter == 0) return;
        for (int i = 0; i < row.Length; i++)
        {
            int left = i < stride ? 0 : row[i - stride];
            int up = prior[i];
            int upperLeft = i < stride ? 0 : prior[i - stride];
            int predictor = filter switch { 1 => left, 2 => up, 3 => (left + up) / 2, _ => Paeth(left, up, upperLeft) };
            row[i] = unchecked((byte)(row[i] + predictor));
        }
    }

    private static int Paeth(int left, int up, int upperLeft)
    {
        int estimate = left + up - upperLeft;
        int a = Math.Abs(estimate - left), b = Math.Abs(estimate - up), c = Math.Abs(estimate - upperLeft);
        return a <= b && a <= c ? left : b <= c ? up : upperLeft;
    }

    private static void WritePlane(ZLibStream encoder, byte[] data, CancellationToken token)
    {
        for (int i = 0; i < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(65536, data.Length - i);
            encoder.Write(data, i, count);
            i += count;
        }
    }

    private static void UpdateAdler(ReadOnlySpan<byte> bytes, ref uint a, ref uint b)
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

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
            table[i] = crc;
        }
        return table;
    }
}
