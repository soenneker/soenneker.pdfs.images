using System;
using System.Buffers;

namespace Soenneker.Pdfs.Images.Internal;

internal sealed class CompressedBlock : ReadOnlySequenceSegment<byte>
{
    public readonly byte[] Bytes;

    public CompressedBlock(PageBuffers buffers, int capacity)
    {
        Bytes = buffers.Rent(capacity);
        Memory = Bytes;
    }

    public CompressedBlock Append(PageBuffers buffers, int capacity)
    {
        var next = new CompressedBlock(buffers, capacity) { RunningIndex = RunningIndex + Bytes.Length };
        Next = next;
        return next;
    }
}
