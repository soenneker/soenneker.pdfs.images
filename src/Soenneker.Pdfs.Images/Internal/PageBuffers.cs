using System;
using System.Buffers;
using System.Collections.Generic;

namespace Soenneker.Pdfs.Images.Internal;

// A page owns its input, joined PNG chunks and compressed output until AddPage finishes writing.
internal sealed class PageBuffers : IDisposable
{
    private List<byte[]>? _rented;

    // Empty for caller-owned input, which must remain read-only.
    internal Memory<byte> Input { get; private set; }

    internal Memory<byte> RentInput(int length) => Input = Rent(length).AsMemory(0, length);

    internal byte[] Rent(int length)
    {
        if (length == 0)
            return [];

        // Avoid retaining exceptional large images or rounding them up to the next pool bucket.
        if (length > 32 * 1024 * 1024)
            return GC.AllocateUninitializedArray<byte>(length);

        byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
        (_rented ??= []).Add(bytes);
        return bytes;
    }

    public void Dispose()
    {
        Input = default;
        if (_rented is null)
            return;

        foreach (byte[] bytes in _rented)
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        _rented = null;
    }
}
