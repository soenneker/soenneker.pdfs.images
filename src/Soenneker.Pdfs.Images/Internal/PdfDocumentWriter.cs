using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Images.Internal;

internal sealed class PdfDocumentWriter(Stream output)
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly List<long> _offsets = [0, 0, 0];
    private readonly List<int> _pages = [];
    private long _position;

    public int PageCount => _pages.Count;

    public async Task AddPage(PdfImage image, double dpi, CancellationToken token)
    {
        double w = image.Width * 72d / dpi;
        double h = image.Height * 72d / dpi;
        if (w < 0.000001 || h < 0.000001 || w > 14400 || h > 14400)
            throw new InvalidDataException("Page dimensions exceed the supported PDF range. Adjust the DPI.");

        if (PageCount == 0)
            await Write("%PDF-1.7\n%âãÏÓ\n", token).ConfigureAwait(false);

        string width = w.ToString("0.######", Invariant);
        string height = h.ToString("0.######", Invariant);
        string mask = "";
        if (image.Alpha is not null)
        {
            int alphaId = _offsets.Count;
            await ImageObject(image, $"/ColorSpace /DeviceGray /BitsPerComponent {image.AlphaBits} /Filter /FlateDecode", image.Alpha, token).ConfigureAwait(false);
            mask = $" /SMask {alphaId} 0 R";
        }

        int imageId = _offsets.Count;
        await ImageObject(image, image.Dictionary + mask, image.Data, token).ConfigureAwait(false);
        string matrix = image.Orientation switch
        {
            2 => $"-{width} 0 0 {height} {width} 0",
            3 => $"-{width} 0 0 -{height} {width} {height}",
            4 => $"{width} 0 0 -{height} 0 {height}",
            5 => $"0 -{width} -{height} 0 {height} {width}",
            6 => $"0 -{width} {height} 0 0 {width}",
            7 => $"0 {width} {height} 0 0 0",
            8 => $"0 {width} -{height} 0 {height} 0",
            _ => $"{width} 0 0 {height} 0 0"
        };
        int contentsId = _offsets.Count;
        await StreamObject("", Encoding.ASCII.GetBytes($"q\n{matrix} cm\n/Im0 Do\nQ\n"), token).ConfigureAwait(false);
        if (image.Orientation >= 5)
            (width, height) = (height, width);
        int pageId = _offsets.Count;
        _pages.Add(pageId);
        await StartObject(pageId, token).ConfigureAwait(false);
        await Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << /XObject << /Im0 {imageId} 0 R >> >> /Contents {contentsId} 0 R >>\nendobj\n", token).ConfigureAwait(false);
    }

    private Task ImageObject(PdfImage image, string dictionary, ReadOnlyMemory<byte> data, CancellationToken token) =>
        StreamObject($"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} {dictionary}", data, token);

    private async Task StreamObject(string dictionary, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        await StartObject(_offsets.Count, token).ConfigureAwait(false);
        await Write($"<< {dictionary} /Length {data.Length} >>\nstream\n", token).ConfigureAwait(false);
        await output.WriteAsync(data, token).ConfigureAwait(false);
        _position += data.Length;
        await Write("\nendstream\nendobj\n", token).ConfigureAwait(false);
    }

    public async Task Finish(CancellationToken token)
    {
        await StartObject(1, token).ConfigureAwait(false);
        await Write("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n", token).ConfigureAwait(false);
        await StartObject(2, token).ConfigureAwait(false);
        await Write($"<< /Type /Pages /Count {PageCount} /Kids [", token).ConfigureAwait(false);
        foreach (int id in _pages)
            await Write($"{id} 0 R ", token).ConfigureAwait(false);
        await Write("] >>\nendobj\n", token).ConfigureAwait(false);

        long start = _position;
        await Write($"xref\n0 {_offsets.Count}\n0000000000 65535 f \n", token).ConfigureAwait(false);
        for (int i = 1; i < _offsets.Count; i++)
            await Write(_offsets[i].ToString("D10", Invariant) + " 00000 n \n", token).ConfigureAwait(false);
        await Write($"trailer\n<< /Size {_offsets.Count} /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n", token).ConfigureAwait(false);
    }

    private Task StartObject(int id, CancellationToken token)
    {
        if (_position > 9_999_999_999L)
            throw new InvalidDataException("PDF exceeds the classic cross-reference table size limit.");
        if (id == _offsets.Count)
            _offsets.Add(_position);
        else
            _offsets[id] = _position;
        return Write($"{id} 0 obj\n", token);
    }

    private async Task Write(string value, CancellationToken token)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(value);
        await output.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
        _position += bytes.Length;
    }
}
