using System;
using System.Buffers.Binary;
using System.Buffers;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Images.Internal;

internal static class JpegReader
{
    public static PdfImage Read(ReadOnlyMemory<byte> input, int maxPixels, double dpi, bool removePhotoMetadata, CancellationToken token)
    {
        ReadOnlySpan<byte> bytes = input.Span;
        if (!bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8]))
            throw new InvalidDataException("Expected a JPEG or PNG image.");

        int width = 0, height = 0, components = 0, orientation = 1, adobeTransform = -1;
        bool scanned = false;
        // The usual contiguous metadata block needs only two slices of the input.
        MemoryStream? filtered = null;
        int prefixLength = 0;
        int retainedStart = 0;
        int pos = 2;
        while (pos < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            int markerStart = pos;
            if (bytes[pos++] != 0xff)
                break;
            while (pos < bytes.Length && bytes[pos] == 0xff)
                pos++;
            if (pos == bytes.Length)
                break;
            int marker = bytes[pos++];
            if (marker == 0xd9 && scanned)
            {
                string color = components switch { 1 => "/DeviceGray", 3 => "/DeviceRGB", _ => "/DeviceCMYK" };
                string decode = components == 4 && adobeTransform >= 0 ? " /Decode [1 0 1 0 1 0 1 0]" : "";
                if (adobeTransform == 0 && components > 1)
                    decode += " /DecodeParms << /ColorTransform 0 >>";
                ReadOnlyMemory<byte> payload = input[..pos];
                ReadOnlyMemory<byte> prefix = default;
                if (filtered is not null)
                {
                    filtered.Write(bytes[retainedStart..pos]);
                    payload = filtered.GetBuffer().AsMemory(0, (int)filtered.Length);
                }
                else if (retainedStart > 0)
                {
                    prefix = input[..prefixLength];
                    payload = input[retainedStart..pos];
                }
                return new PdfImage(width, height, $"/ColorSpace {color} /BitsPerComponent 8 /Filter /DCTDecode{decode}", new ReadOnlySequence<byte>(payload), Orientation: orientation, Prefix: prefix);
            }

            if (bytes.Length - pos < 2)
                break;
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[pos..]);
            if (length < 2 || length > bytes.Length - pos)
                break;
            ReadOnlySpan<byte> segment = bytes.Slice(pos + 2, length - 2);
            pos += length;

            if (removePhotoMetadata && marker is 0xe1 or 0xed or 0xfe)
            {
                if (retainedStart == 0)
                    prefixLength = markerStart;
                else if (markerStart > retainedStart)
                {
                    if (filtered is null)
                    {
                        filtered = new MemoryStream();
                        filtered.Write(bytes[..prefixLength]);
                    }
                    filtered.Write(bytes[retainedStart..markerStart]);
                }
                retainedStart = pos;
            }

            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (width != 0 || segment.Length < 6 || segment[0] != 8)
                    throw new InvalidDataException("Expected a single 8-bit JPEG frame.");
                components = segment[5];
                if (components is not (1 or 3 or 4) || segment.Length != 6 + 3 * components)
                    throw new InvalidDataException("Unsupported JPEG component layout.");
                height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
                ImageLimits.CheckDimensions(width, height, maxPixels, dpi);
            }
            else if (marker == 0xe1 && segment.StartsWith("Exif\0\0"u8))
                orientation = ReadOrientation(segment[6..]);
            else if (marker == 0xee && segment.Length >= 12 && segment.StartsWith("Adobe"u8))
                adobeTransform = segment[11];
            else if (marker == 0xda)
            {
                if (width == 0 || segment.Length < 4 || segment[0] == 0 || segment.Length != 4 + 2 * segment[0])
                    throw new InvalidDataException("Invalid JPEG scan header.");
                scanned = true;
                // Entropy-coded data escapes literal FF bytes and may contain restart markers.
                while (pos < bytes.Length)
                {
                    int next = bytes[pos..].IndexOf((byte)0xff);
                    if (next < 0)
                        throw new InvalidDataException("Missing JPEG end marker.");
                    pos += next;
                    while (pos + 1 < bytes.Length && bytes[pos + 1] == 0xff)
                        pos++;
                    if (pos + 1 >= bytes.Length || bytes[pos + 1] is not (0 or >= 0xd0 and <= 0xd7))
                        break;
                    pos += 2;
                    token.ThrowIfCancellationRequested();
                }
            }
        }

        throw new InvalidDataException("Incomplete or unsupported JPEG.");
    }

    private static int ReadOrientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
            return 1;
        bool little = tiff.StartsWith("II"u8);
        if ((!little && !tiff.StartsWith("MM"u8)) || U16(tiff[2..], little) != 42)
            return 1;
        uint offset = little ? BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]) : BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]);
        if (offset > tiff.Length - 2)
            return 1;
        ReadOnlySpan<byte> directory = tiff[(int)offset..];
        int count = Math.Min(U16(directory, little), (directory.Length - 2) / 12);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = directory[(2 + i * 12)..];
            if (U16(entry, little) == 274 && U16(entry[2..], little) == 3 &&
                (little ? BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) : BinaryPrimitives.ReadUInt32BigEndian(entry[4..])) == 1)
            {
                int value = U16(entry[8..], little);
                return value is >= 1 and <= 8 ? value : 1;
            }
        }
        return 1;
    }

    private static int U16(ReadOnlySpan<byte> bytes, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);
}
