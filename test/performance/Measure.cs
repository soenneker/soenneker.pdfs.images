#:project ../../src/Soenneker.Pdfs.Images/Soenneker.Pdfs.Images.csproj
using System.Diagnostics;
using System.Globalization;
using Soenneker.Pdfs.Images;

// dotnet run --file test/performance/Measure.cs -c Release -- image1.png image2.jpg
if (args.Length == 0)
{
    Console.Error.WriteLine("Supply one or more image files.");
    return 1;
}

var options = new ImagePdfOptions { RemoveJpegPhotoMetadata = true };
Console.WriteLine("file,mean_ms,managed_bytes_per_conversion");
foreach (string path in args)
{
    byte[] bytes = await File.ReadAllBytesAsync(path);
    using var input = new MemoryStream(bytes, 0, bytes.Length, false, true);
    async Task Convert()
    {
        input.Position = 0;
        await ImagePdfWriter.WriteAsync(input, Stream.Null, options);
    }

    await Convert();
    await Convert();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    const int iterations = 10;
    long allocated = GC.GetTotalAllocatedBytes(true);
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < iterations; i++)
        await Convert();
    double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds / iterations;
    long meanBytes = (GC.GetTotalAllocatedBytes(true) - allocated) / iterations;
    string file = Path.GetFileName(path).Replace("\"", "\"\"");
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"\"{file}\",{milliseconds:F2},{meanBytes}"));
}
return 0;
