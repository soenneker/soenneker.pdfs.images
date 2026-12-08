[![](https://img.shields.io/nuget/v/soenneker.pdfs.images.svg?style=for-the-badge)](https://www.nuget.org/packages/soenneker.pdfs.images/)
[![](https://img.shields.io/github/actions/workflow/status/soenneker/soenneker.pdfs.images/build-and-test.yml?style=for-the-badge)](https://github.com/soenneker/soenneker.pdfs.images/actions/workflows/build-and-test.yml)
[![](https://img.shields.io/nuget/dt/soenneker.pdfs.images.svg?style=for-the-badge)](https://www.nuget.org/packages/soenneker.pdfs.images/)
[![](https://img.shields.io/github/actions/workflow/status/soenneker/soenneker.pdfs.images/codeql.yml?style=for-the-badge)](https://github.com/soenneker/soenneker.pdfs.images/actions/workflows/codeql.yml)

# ![](https://user-images.githubusercontent.com/4441470/224455560-91ed3ee7-f510-4041-a8d2-3fc093025112.png) Soenneker.Pdfs.Images
### Creates PDF documents from JPEG and PNG images in managed C#.

## Installation

```
dotnet add package Soenneker.Pdfs.Images
```

## Usage

```csharp
using Soenneker.Pdfs.Images;

await ImagePdfWriter.WriteFileAsync(
    ["cover.jpg", "diagram.png"],
    "report.pdf",
    new ImagePdfOptions { Dpi = 150 },
    cancellationToken);
```

Each input becomes one page, in order. Page dimensions in PDF points are pixels × 72 / DPI. The default is 96 DPI. JPEG EXIF orientation is applied to the page. Supply the DPI explicitly when the physical size matters.

For a single image stream, call `WriteAsync(image, destination, options, cancellationToken)`. The same method accepts an `IEnumerable<Stream>`. Both work with non-seekable streams and leave caller-owned streams open. Start with an empty destination. A failed stream conversion can leave a partial PDF. The file overload writes a temporary file beside the destination and replaces it after success.

## Supported images

| Input | PDF representation |
| --- | --- |
| 8-bit baseline, extended sequential, and progressive JPEG | Original compressed scan data, including grayscale, RGB and CMYK images |
| Static PNG | Grayscale or RGB with lossless compression, including indexed color, Adam7 interlacing, alpha channels and transparency keys |

PNG preserves 16-bit samples and expands packed 1-, 2-, and 4-bit samples to 8 bits. Output uses PDF device color spaces. Embedded color profiles and image density metadata are ignored. JPEG metadata is retained by default. Set `RemoveJpegPhotoMetadata = true` to omit EXIF (including GPS), XMP, Photoshop/IPTC, and JPEG comments. The option removes APP1, APP13, and COM segments. Other application segments and visible image content are preserved. JPEG scan data is passed through without decoding. This converter does not validate every compressed JPEG coefficient.

## Resource limits

`ImagePdfOptions` defaults to 1,000 pages, 64 MiB encoded per image, 32 million pixels per image, 256 million pixels per document, and 512 MiB total encoded input. Use `MaxTotalPixels` to tune the document budget. Invalid image data and exceeded input limits raise `InvalidDataException` with the one-based image number. Conversion processes one image at a time. Eligible opaque PNGs reuse their validated compressed scanlines. For Adam7 images, independent readers assemble one output row at a time. Decoded pixel storage scales with row width, and encoded input and compressed PDF image data are buffered per image. Set limits appropriate for your application's memory budget and concurrency. PDF pages support up to 14,400 points per side.
