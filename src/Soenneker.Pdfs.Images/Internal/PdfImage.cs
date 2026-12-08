namespace Soenneker.Pdfs.Images.Internal;

internal sealed record PdfImage(int Width, int Height, string Dictionary, System.ReadOnlyMemory<byte> Data, byte[]? Alpha = null, int Orientation = 1, int AlphaBits = 8);
