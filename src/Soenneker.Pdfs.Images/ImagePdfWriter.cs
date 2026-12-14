using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Pdfs.Images.Internal;

namespace Soenneker.Pdfs.Images;

/// <summary>Creates image-sized PDF pages from JPEG and PNG streams.</summary>
public static class ImagePdfWriter
{
    /// <summary>Writes a single image as a PDF. Input and output ownership and failure behavior match the multi-image overload.</summary>
    public static Task WriteAsync(Stream image, Stream destination, ImagePdfOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        return WriteAsync([image], destination, options, cancellationToken);
    }

    /// <summary>Writes one page per image in enumeration order. Reads inputs from their current positions and leaves all caller streams open.
    /// Supply an empty destination. A failed or canceled conversion can leave partial output.</summary>
    public static async Task WriteAsync(IEnumerable<Stream> images, Stream destination, ImagePdfOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite || (destination.CanSeek && (destination.Position != 0 || destination.Length != 0)))
            throw new ArgumentException("Supply an empty writable destination.", nameof(destination));

        options ??= new ImagePdfOptions();
        if (!double.IsFinite(options.Dpi) || options.Dpi <= 0 || options.MaxPages <= 0 || options.MaxImageBytes <= 0 ||
            options.MaxPixels <= 0 || options.MaxTotalImageBytes <= 0 || options.MaxTotalPixels <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Density and resource limits must be positive and finite.");

        cancellationToken.ThrowIfCancellationRequested();
        using var document = new PdfDocumentWriter(destination);
        long remainingBytes = options.MaxTotalImageBytes;
        long remainingPixels = options.MaxTotalPixels;

        foreach (Stream image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int imageNumber = document.PageCount + 1;
            if (document.PageCount >= options.MaxPages)
                throw new InvalidDataException($"Image {imageNumber} exceeds the configured page limit of {options.MaxPages}.");
            if (image is null || !image.CanRead || ReferenceEquals(image, destination))
                throw new ArgumentException($"Image {imageNumber} must be a readable stream distinct from the destination.", nameof(images));

            using var buffers = new PageBuffers();
            long limit = Math.Min(remainingBytes, options.MaxImageBytes);
            ReadOnlyMemory<byte> data = await ReadInput(image, buffers, limit, imageNumber, cancellationToken).ConfigureAwait(false);
            remainingBytes -= data.Length;
            int pixelLimit = (int)Math.Min(remainingPixels, options.MaxPixels);
            PdfImage parsed;
            try
            {
                parsed = data.Span.StartsWith(PngDecoder.Signature)
                    ? PngDecoder.Read(data, buffers, pixelLimit, options.Dpi, cancellationToken)
                    : JpegReader.Read(data, pixelLimit, options.Dpi, options.RemoveJpegPhotoMetadata, cancellationToken);
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"Image {imageNumber}: {ex.Message}", ex);
            }

            remainingPixels -= (long)parsed.Width * parsed.Height;
            await document.AddPage(parsed, options.Dpi, cancellationToken).ConfigureAwait(false);
        }

        if (document.PageCount == 0)
            throw new ArgumentException("Supply at least one image.", nameof(images));
        await document.Finish(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ReadOnlyMemory<byte>> ReadInput(Stream image, PageBuffers buffers, long limit, int imageNumber, CancellationToken token)
    {
        // An exact MemoryStream exposes its backing storage without bypassing subclass read overrides.
        if (image.GetType() == typeof(MemoryStream) && ((MemoryStream)image).TryGetBuffer(out var segment))
        {
            long remaining = image.Length - image.Position;
            if (remaining > limit)
                throw ByteLimit(imageNumber, limit);
            if (remaining <= 0)
                return ReadOnlyMemory<byte>.Empty;
            var data = segment.AsMemory((int)image.Position, (int)remaining);
            image.Position = image.Length;
            return data;
        }

        // Size ordinary file and memory inputs once. File contents can change while being read.
        if (image.GetType() == typeof(MemoryStream) || (image.GetType() == typeof(FileStream) && image.CanSeek))
        {
            long remaining = Math.Max(0, image.Length - image.Position);
            if (remaining > limit)
                throw ByteLimit(imageNumber, limit);
            Memory<byte> bytes = buffers.RentInput((int)remaining);
            int count = await image.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
            if (count != bytes.Length || image.GetType() == typeof(MemoryStream))
                return bytes[..count];
            return await ReadBuffered(image, buffers, bytes, limit, imageNumber, token).ConfigureAwait(false);
        }
        return await ReadBuffered(image, buffers, ReadOnlyMemory<byte>.Empty, limit, imageNumber, token).ConfigureAwait(false);
    }

    private static async ValueTask<ReadOnlyMemory<byte>> ReadBuffered(Stream image, PageBuffers buffers, ReadOnlyMemory<byte> prefix, long limit,
        int imageNumber, CancellationToken token)
    {
        const int blockSize = 65536;
        List<byte[]>? fullBlocks = null;
        int length = prefix.Length;
        byte[] block = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            while (true)
            {
                int requested = (int)Math.Min(blockSize, limit - length + 1);
                int count = await image.ReadAtLeastAsync(block.AsMemory(0, requested), requested, false, token).ConfigureAwait(false);
                if (count > limit - length)
                    throw ByteLimit(imageNumber, limit);
                length += count;
                if (count < blockSize)
                {
                    if (length == prefix.Length)
                        return prefix;
                    Memory<byte> data = buffers.RentInput(length);
                    prefix.Span.CopyTo(data.Span);
                    int offset = prefix.Length;
                    if (fullBlocks is not null)
                    {
                        foreach (byte[] full in fullBlocks)
                        {
                            full.AsSpan(0, blockSize).CopyTo(data.Span[offset..]);
                            offset += blockSize;
                        }
                    }
                    block.AsSpan(0, count).CopyTo(data.Span[offset..]);
                    return data;
                }
                byte[] next = ArrayPool<byte>.Shared.Rent(blockSize);
                (fullBlocks ??= []).Add(block);
                block = next;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block, clearArray: true);
            if (fullBlocks is not null)
            {
                foreach (byte[] full in fullBlocks)
                    ArrayPool<byte>.Shared.Return(full, clearArray: true);
            }
        }
    }

    private static InvalidDataException ByteLimit(int imageNumber, long limit) =>
        new($"Image {imageNumber} exceeds the available encoded byte budget ({limit} bytes).");

    /// <summary>Converts files in order, opening one input at a time. Replaces the destination only after successful conversion.</summary>
    public static async Task WriteFileAsync(IEnumerable<string> imagePaths, string destinationPath, ImagePdfOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imagePaths);
        string target = Path.GetFullPath(destinationPath);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        try
        {
            await using (output.ConfigureAwait(false))
                await WriteAsync(OpenFiles(imagePaths), output, options, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static IEnumerable<Stream> OpenFiles(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            yield return input;
        }
    }
}
