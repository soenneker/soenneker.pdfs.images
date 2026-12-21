using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Images.Tests;

public sealed class ImagePdfWriterTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Test]
    public async Task ReusedInputMatchesBorrowedPagesOfDifferentLengths()
    {
        byte[] jpeg = File.ReadAllBytes(Fixture("rotated.jpg"));
        byte[] png = File.ReadAllBytes(Fixture("rgba.png"));
        byte[] original = (byte[])jpeg.Clone();
        using var first = new MemoryStream(jpeg);
        using var second = new MemoryStream(png);
        using var third = new MemoryStream(jpeg, 0, jpeg.Length, false, true);
        using var fourth = new MemoryStream(png);
        using var output = new MemoryStream();
        await ImagePdfWriter.WriteAsync([first, second, third, fourth], output);

        using var a = new MemoryStream(jpeg, 0, jpeg.Length, false, true);
        using var b = new MemoryStream(png, 0, png.Length, false, true);
        using var c = new MemoryStream(jpeg, 0, jpeg.Length, false, true);
        using var e = new MemoryStream(png, 0, png.Length, false, true);
        using var expected = new MemoryStream();
        await ImagePdfWriter.WriteAsync([a, b, c, e], expected);
        Check(jpeg.AsSpan().SequenceEqual(original));
        Check(output.ToArray().AsSpan().SequenceEqual(expected.ToArray()));
    }

    [Test]
    public async Task MixedPagesPreserveJpegBytesOrientationAndOffsets()
    {
        byte[] jpeg = File.ReadAllBytes(Fixture("rotated.jpg"));
        using var first = new MemoryStream(jpeg);
        using var second = File.OpenRead(Fixture("rgba.png"));
        using var output = new MemoryStream();
        await ImagePdfWriter.WriteAsync([first, second], output, new ImagePdfOptions { Dpi = 72 });
        byte[] bytes = output.ToArray();
        string pdf = Encoding.Latin1.GetString(bytes);
        Check(bytes.AsSpan().IndexOf(jpeg) >= 0);
        Check(pdf.Contains("/Count 2") && pdf.IndexOf("/MediaBox [0 0 32 64]", StringComparison.Ordinal) <
              pdf.IndexOf("/MediaBox [0 0 64 32]", StringComparison.Ordinal));
        Check(pdf.Contains("0 -64 32 0 0 64 cm") && pdf.Contains("/SMask"));
        int xref = int.Parse(Regex.Match(pdf, @"startxref\n(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        string[] lines = pdf[xref..].Split('\n');
        Check(lines[0] == "xref");
        int entries = int.Parse(lines[1].Split(' ')[1], CultureInfo.InvariantCulture);
        for (int id = 1; id < entries; id++)
        {
            int offset = int.Parse(lines[2 + id][..10], CultureInfo.InvariantCulture);
            Check(pdf.AsSpan(offset).StartsWith($"{id} 0 obj\n"));
        }
        Check(first.CanRead && second.CanRead && output.CanWrite);
    }

    [Test]
    [Arguments("adam7.png")]
    [Arguments("rgba.png")]
    public async Task TransparencyAndInterlacingPreservePixels(string name)
    {
        using var source = File.OpenRead(Fixture(name));
        using var destination = new MemoryStream();
        await ImagePdfWriter.WriteAsync(source, destination);
        byte[][] planes = InflateImages(destination.ToArray());
        Check(planes.Length == 2 && planes[0].Length == 64 * 32 && planes[1].Length == 64 * 32 * 3);
        for (int i = 0; i < planes[0].Length; i++)
        {
            bool left = i % 64 < 32, top = i / 64 < 16;
            Check(planes[0][i] == (left ? 255 : 96));
            byte[] expected = (left, top) switch { (true, true) => [255,0,0], (false, true) => [0,255,0], (true, false) => [0,0,255], _ => [255,255,0] };
            Check(planes[1].AsSpan(i * 3, 3).SequenceEqual(expected));
        }
    }

    [Test]
    public async Task SupportsSubBytePaletteAndSixteenBitGray()
    {
        using var output = new MemoryStream();
        using var indexed = File.OpenRead(Fixture("indexed.png"));
        using var gray = File.OpenRead(Fixture("gray16.png"));
        await ImagePdfWriter.WriteAsync([indexed, gray], output);
        byte[][] images = InflateImages(output.ToArray());
        Check(images[0].Distinct().Order().SequenceEqual((byte[])[0,85,170,255]));
        Check(output.ToArray().AsSpan().IndexOf("/Predictor 15 /Columns 4 /Colors 1 /BitsPerComponent 16"u8) >= 0);
        Check(images[2].AsSpan().SequenceEqual((ReadOnlySpan<byte>)[0,0,0,64,0,128,0,255,255]));
    }

    [Test]
    [Arguments("crc")]
    [Arguments("truncated")]
    [Arguments("pixels")]
    [Arguments("bytes")]
    [Arguments("total")]
    [Arguments("pages")]
    public async Task RejectsCorruptionAndLimits(string condition)
    {
        byte[] bytes = File.ReadAllBytes(Fixture(condition == "truncated" ? "rotated.jpg" : "rgba.png"));
        if (condition == "crc") bytes[31] ^= 1;
        if (condition == "truncated") Array.Resize(ref bytes, bytes.Length - 2);
        var options = condition switch
        {
            "pixels" => new ImagePdfOptions { MaxPixels = 1 },
            "bytes" => new ImagePdfOptions { MaxImageBytes = bytes.Length - 1 },
            "total" => new ImagePdfOptions { MaxTotalImageBytes = bytes.Length },
            "pages" => new ImagePdfOptions { MaxPages = 1 },
            _ => new ImagePdfOptions()
        };
        using var first = new MemoryStream(bytes);
        using var second = new MemoryStream(bytes);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => ImagePdfWriter.WriteAsync([first, second], output, options));
    }

    [Test]
    public async Task PixelBudgetIsCumulativeAndReportsTheFailingPage()
    {
        using var first = File.OpenRead(Fixture("rgba.png"));
        using var second = File.OpenRead(Fixture("rotated.jpg"));
        using var output = new MemoryStream();
        var options = new ImagePdfOptions { MaxTotalPixels = 4095 };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ImagePdfWriter.WriteAsync([first, second], output, options));
        Check(error!.Message.Contains("Image 2") && error.Message.Contains("2047"));
        first.Position = second.Position = 0;
        output.SetLength(0);
        await ImagePdfWriter.WriteAsync([first, second], output, options with { MaxTotalPixels = 4096 });
    }

    [Test]
    public async Task PhotoMetadataRemovalPreservesOrientationAndScanBytes()
    {
        byte[] jpeg = File.ReadAllBytes(Fixture("rotated.jpg"));
        // Insert APP13 after SOI and a comment after the last progressive scan.
        byte[] tagged = [.. jpeg[..2], 255, 237, 0, 8, .. "secret"u8, .. jpeg[2..^2],
                         255, 254, 0, 9, .. "private"u8, .. jpeg[^2..]];
        using var input = new MemoryStream(tagged);
        using var output = new MemoryStream();
        await ImagePdfWriter.WriteAsync(input, output, new ImagePdfOptions { RemoveJpegPhotoMetadata = true, Dpi = 72 });
        byte[] pdf = output.ToArray();
        Check(pdf.AsSpan().IndexOf("Exif"u8) < 0 && pdf.AsSpan().IndexOf("secret"u8) < 0 && pdf.AsSpan().IndexOf("private"u8) < 0);
        Check(pdf.AsSpan().IndexOf("/MediaBox [0 0 32 64]"u8) >= 0);
        int start = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[255, 218]);
        Check(start > 0 && pdf.AsSpan().IndexOf(jpeg.AsSpan(start)) >= 0);
    }

    [Test]
    public async Task SupportsNonSeekableStreams()
    {
        using var compressedImage = new MemoryStream();
        using (var encoder = new GZipStream(compressedImage, CompressionMode.Compress, true))
            await encoder.WriteAsync(File.ReadAllBytes(Fixture("indexed.png")));
        compressedImage.Position = 0;
        using var image = new GZipStream(compressedImage, CompressionMode.Decompress);
        using var compressedPdf = new MemoryStream();
        using (var destination = new GZipStream(compressedPdf, CompressionMode.Compress, true))
        {
            Check(!image.CanSeek && !destination.CanSeek);
            await ImagePdfWriter.WriteAsync(image, destination);
            Check(image.CanRead && destination.CanWrite);
        }
        compressedPdf.Position = 0;
        using var decoder = new GZipStream(compressedPdf, CompressionMode.Decompress);
        using var pdf = new MemoryStream();
        await decoder.CopyToAsync(pdf);
        Check(InflateImages(pdf.ToArray()).Length == 2);
    }

    [Test]
    public async Task RejectsEmptyInputAndNonemptyDestination()
    {
        using var empty = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => ImagePdfWriter.WriteAsync(Array.Empty<Stream>(), empty));
        using var image = File.OpenRead(Fixture("rgba.png"));
        using var existing = new MemoryStream(new byte[16]);
        await Assert.ThrowsAsync<ArgumentException>(() => ImagePdfWriter.WriteAsync(image, existing));
        Check(image.Position == 0 && existing.Position == 0);
    }

    [Test]
    public async Task FileReplacementIsAtomicOnLateFailureAndCancellation()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        string target = Path.Combine(directory, "report.pdf");
        try
        {
            await File.WriteAllTextAsync(target, "original");
            await Assert.ThrowsAsync<FileNotFoundException>(() => ImagePdfWriter.WriteFileAsync([Fixture("gray16.png"), Path.Combine(directory,"missing")], target));
            await Assert.ThrowsAsync<OperationCanceledException>(() => ImagePdfWriter.WriteFileAsync([Fixture("gray16.png")], target, cancellationToken: new CancellationToken(true)));
            Check(File.ReadAllText(target) == "original" && Directory.GetFiles(directory).Length == 1);
            await ImagePdfWriter.WriteFileAsync([Fixture("gray16.png")], target);
            Check(File.ReadAllText(target).StartsWith("%PDF-", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(target);
            Directory.Delete(directory);
        }
    }

    [Test]
    public async Task InterlacedRowsRetainSixteenBitColorAndAlpha()
    {
        using var input = File.OpenRead(Fixture("odd-adam7.png"));
        using var output = new MemoryStream();
        await ImagePdfWriter.WriteAsync(input, output);
        byte[][] planes = InflateImages(output.ToArray());
        for (int y = 0; y < 3; y++)
        for (int x = 0; x < 5; x++)
        {
            int pixel = y * 5 + x;
            Check(Sample(planes[0], pixel) == 65535 - 6000 * x - 877 * y);
            Check(Sample(planes[1], pixel * 3) == x * 12103);
            Check(Sample(planes[1], pixel * 3 + 1) == y * 20001);
            Check(Sample(planes[1], pixel * 3 + 2) == 337 * x + 514 * y);
        }

        static int Sample(byte[] data, int index) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index * 2));
    }

    [Test]
    public async Task BorrowedInputRespectsSegmentOriginAndPosition()
    {
        byte[] jpeg = File.ReadAllBytes(Fixture("rotated.jpg"));
        byte[] padded = [1, 2, 3, .. jpeg, 4];
        using var input = new MemoryStream(padded, 1, jpeg.Length + 2, false, true) { Position = 2 };
        using var output = new MemoryStream();
        await ImagePdfWriter.WriteAsync(input, output, new ImagePdfOptions { MaxImageBytes = jpeg.Length });
        Check(input.Position == input.Length && output.ToArray().AsSpan().IndexOf(jpeg) >= 0);
        Check(padded.AsSpan(3, jpeg.Length).SequenceEqual(jpeg));
    }

    private static byte[][] InflateImages(byte[] pdf)
    {
        string text = Encoding.Latin1.GetString(pdf);
        return Regex.Matches(text, @"/Subtype /Image [^\n]*?/Length (\d+) >>\nstream\n").Select(match =>
        {
            int length = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            using var source = new MemoryStream(pdf, match.Index + match.Length, length);
            using var inflater = new ZLibStream(source, CompressionMode.Decompress);
            using var data = new MemoryStream();
            inflater.CopyTo(data);
            return data.ToArray();
        }).ToArray();
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException(expression);
    }
}
