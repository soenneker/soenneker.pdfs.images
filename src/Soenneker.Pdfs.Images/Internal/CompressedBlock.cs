using System;
using System.Buffers;

namespace Soenneker.Pdfs.Images.Internal;

internal sealed class CompressedBlock : ReadOnlySequenceSegment<byte>
{
    public readonly byte[] Bytes;

    public CompressedBlock(int capacity)
    {
        Bytes = GC.AllocateUninitializedArray<byte>(capacity);
        Memory = Bytes;
    }

    public CompressedBlock Append(int capacity)
    {
        var next = new CompressedBlock(capacity) { RunningIndex = RunningIndex + Bytes.Length };
        Next = next;
        return next;
    }
}
