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
        var document = new PdfDocumentWriter(destination);
        long remainingBytes = options.MaxTotalImageBytes;
        long remainingPixels = options.MaxTotalPixels;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            foreach (Stream image in images)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int imageNumber = document.PageCount + 1;
                if (document.PageCount >= options.MaxPages)
                    throw new InvalidDataException($"Image {imageNumber} exceeds the configured page limit of {options.MaxPages}.");
                if (image is null || !image.CanRead || ReferenceEquals(image, destination))
                    throw new ArgumentException($"Image {imageNumber} must be a readable stream distinct from the destination.", nameof(images));

                using var encoded = new MemoryStream();
                long limit = Math.Min(remainingBytes, options.MaxImageBytes);
                int count;
                while ((count = await image.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - encoded.Length + 1)), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (count > limit - encoded.Length)
                        throw new InvalidDataException($"Image {imageNumber} exceeds the available encoded byte budget ({limit} bytes).");
                    encoded.Write(buffer, 0, count);
                }

                remainingBytes -= encoded.Length;
                ReadOnlyMemory<byte> data = encoded.GetBuffer().AsMemory(0, (int)encoded.Length);
                int pixelLimit = (int)Math.Min(remainingPixels, options.MaxPixels);
                PdfImage parsed;
                try
                {
                    parsed = data.Span.StartsWith(PngDecoder.Signature)
                        ? PngDecoder.Read(data, pixelLimit, options.Dpi, cancellationToken)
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
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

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
