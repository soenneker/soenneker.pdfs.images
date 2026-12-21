using System;
using System.Collections.Generic;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Images.Internal;

internal sealed class PdfDocumentWriter(Stream output) : IDisposable
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly List<long> _offsets = [0, 0, 0];
    private readonly List<int> _pages = [];
    // _position includes buffered bytes so cross-reference offsets are independent of flush boundaries.
    private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(4096);
    private int _buffered;
    private long _position;

    public int PageCount => _pages.Count;

    public async Task AddPage(PdfImage image, double dpi, CancellationToken token)
    {
        double w = image.Width * 72d / dpi;
        double h = image.Height * 72d / dpi;

        if (PageCount == 0)
            await Write("%PDF-1.7\n%âãÏÓ\n", token).ConfigureAwait(false);

        string width = w.ToString("0.######", Invariant);
        string height = h.ToString("0.######", Invariant);
        string mask = "";
        if (!image.Alpha.IsEmpty)
        {
            int alphaId = _offsets.Count;
            await ImageObject(image, $"/ColorSpace /DeviceGray /BitsPerComponent {image.AlphaBits} /Filter /FlateDecode", image.Alpha, token).ConfigureAwait(false);
            mask = $" /SMask {alphaId} 0 R";
        }

        int imageId = _offsets.Count;
        await ImageObject(image, image.Dictionary + mask, image.Data, token, image.Prefix).ConfigureAwait(false);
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
        await StartObject(contentsId, token).ConfigureAwait(false);
        const string suffix = " cm\n/Im0 Do\nQ\n";
        int length = 2 + matrix.Length + suffix.Length;
        await Write($"<<  /Length {length} >>\nstream\nq\n{matrix}{suffix}\nendstream\nendobj\n", token).ConfigureAwait(false);
        if (image.Orientation >= 5)
            (width, height) = (height, width);
        int pageId = _offsets.Count;
        _pages.Add(pageId);
        await StartObject(pageId, token).ConfigureAwait(false);
        await Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << /XObject << /Im0 {imageId} 0 R >> >> /Contents {contentsId} 0 R >>\nendobj\n", token).ConfigureAwait(false);
    }

    private Task ImageObject(PdfImage image, string dictionary, ReadOnlySequence<byte> data, CancellationToken token, ReadOnlyMemory<byte> prefix = default) =>
        StreamObject($"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} {dictionary}", data, token, prefix);

    private async Task StreamObject(string dictionary, ReadOnlySequence<byte> data, CancellationToken token, ReadOnlyMemory<byte> prefix = default)
    {
        await StartObject(_offsets.Count, token).ConfigureAwait(false);
        await Write($"<< {dictionary} /Length {prefix.Length + data.Length} >>\nstream\n", token).ConfigureAwait(false);
        if (!prefix.IsEmpty)
            await WritePayload(prefix, token).ConfigureAwait(false);
        foreach (ReadOnlyMemory<byte> block in data)
            await WritePayload(block, token).ConfigureAwait(false);
        _position += prefix.Length + data.Length;
        await Write("\nendstream\nendobj\n", token).ConfigureAwait(false);
    }

    public async Task Finish(CancellationToken token)
    {
        await StartObject(1, token).ConfigureAwait(false);
        await Write("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n", token).ConfigureAwait(false);
        await StartObject(2, token).ConfigureAwait(false);
        await Write($"<< /Type /Pages /Count {PageCount} /Kids [", token).ConfigureAwait(false);
        foreach (int id in _pages)
        {
            if (_buffer.Length - _buffered < 16)
                await Flush(token).ConfigureAwait(false);
            if (!Utf8.TryWrite(_buffer.AsSpan(_buffered), Invariant, $"{id} 0 R ", out int count))
                throw new InvalidDataException("Invalid PDF page reference.");
            Advance(count);
        }
        await Write("] >>\nendobj\n", token).ConfigureAwait(false);

        long start = _position;
        await Write($"xref\n0 {_offsets.Count}\n0000000000 65535 f \n", token).ConfigureAwait(false);
        for (int i = 1; i < _offsets.Count; i++)
        {
            if (_buffer.Length - _buffered < 20)
                await Flush(token).ConfigureAwait(false);
            if (!Utf8.TryWrite(_buffer.AsSpan(_buffered), Invariant, $"{_offsets[i]:D10} 00000 n \n", out int count))
                throw new InvalidDataException("Invalid PDF cross-reference offset.");
            Advance(count);
        }
        await Write($"trailer\n<< /Size {_offsets.Count} /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n", token).ConfigureAwait(false);
        await Flush(token).ConfigureAwait(false);
    }

    private async ValueTask StartObject(int id, CancellationToken token)
    {
        if (_position > 9_999_999_999L)
            throw new InvalidDataException("PDF exceeds the classic cross-reference table size limit.");
        if (id == _offsets.Count)
            _offsets.Add(_position);
        else
            _offsets[id] = _position;
        if (_buffer.Length - _buffered < 18)
            await Flush(token).ConfigureAwait(false);
        if (!Utf8.TryWrite(_buffer.AsSpan(_buffered), Invariant, $"{id} 0 obj\n", out int count))
            throw new InvalidDataException("Invalid PDF object number.");
        Advance(count);
    }

    private void Advance(int count)
    {
        _buffered += count;
        _position += count;
    }

    private async ValueTask Write(string value, CancellationToken token)
    {
        // All syntax strings are bounded; variable-length arrays are emitted one entry at a time.
        if (value.Length > _buffer.Length - _buffered)
            await Flush(token).ConfigureAwait(false);
        Advance(Encoding.Latin1.GetBytes(value, _buffer.AsSpan(_buffered)));
    }

    private async ValueTask WritePayload(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (data.Length <= _buffer.Length - _buffered)
        {
            data.Span.CopyTo(_buffer.AsSpan(_buffered));
            _buffered += data.Length;
            return;
        }
        await Flush(token).ConfigureAwait(false);
        await output.WriteAsync(data, token).ConfigureAwait(false);
    }

    private async ValueTask Flush(CancellationToken token)
    {
        if (_buffered == 0) return;
        await output.WriteAsync(_buffer.AsMemory(0, _buffered), token).ConfigureAwait(false);
        _buffered = 0;
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
}
