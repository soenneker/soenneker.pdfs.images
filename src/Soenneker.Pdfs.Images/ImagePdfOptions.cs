namespace Soenneker.Pdfs.Images;

/// <summary>Controls physical page size and resource limits for one conversion.</summary>
public sealed record ImagePdfOptions
{
    /// <summary>Pixels per inch used to size every page. Defaults to 96. Embedded density is ignored.</summary>
    public double Dpi { get; init; } = 96;

    /// <summary>Maximum number of input images.</summary>
    public int MaxPages { get; init; } = 1000;

    /// <summary>Maximum encoded bytes per input image.</summary>
    public int MaxImageBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>Maximum number of pixels per image before decoding.</summary>
    public int MaxPixels { get; init; } = 32_000_000;

    /// <summary>Maximum cumulative encoded input bytes per conversion.</summary>
    public long MaxTotalImageBytes { get; init; } = 512L * 1024 * 1024;
}
