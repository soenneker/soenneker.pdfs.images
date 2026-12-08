using System.IO;

namespace Soenneker.Pdfs.Images.Internal;

internal static class ImageLimits
{
    public static void CheckDimensions(int width, int height, int maxPixels)
    {
        if (width <= 0 || height <= 0 || (long)width * height > maxPixels)
            throw new InvalidDataException("Image dimensions are invalid or exceed the configured pixel limit.");
    }
}
