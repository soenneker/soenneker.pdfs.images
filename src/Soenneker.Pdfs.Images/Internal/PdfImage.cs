using System;
using System.Buffers;

namespace Soenneker.Pdfs.Images.Internal;

internal sealed record PdfImage(int Width, int Height, string Dictionary, ReadOnlySequence<byte> Data, ReadOnlySequence<byte> Alpha = default, int Orientation = 1, int AlphaBits = 8, ReadOnlyMemory<byte> Prefix = default);
