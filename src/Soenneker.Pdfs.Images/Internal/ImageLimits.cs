using System.IO;

namespace Soenneker.Pdfs.Images.Internal;

internal static class ImageLimits
{
    public static void CheckDimensions(int width, int height, int maxPixels, double dpi)
    {
        if (width <= 0 || height <= 0 || (long)width * height > maxPixels)
            throw new InvalidDataException($"Dimensions {width} × {height} are invalid or exceed the available pixel budget ({maxPixels} pixels).");

        double w = width * 72d / dpi;
        double h = height * 72d / dpi;
        if (w < 0.000001 || h < 0.000001 || w > 14400 || h > 14400)
            throw new InvalidDataException("Page dimensions exceed the supported PDF range. Adjust the DPI.");
    }
}
