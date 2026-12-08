#:project ../../src/Soenneker.Pdfs.Images/Soenneker.Pdfs.Images.csproj
using Soenneker.Pdfs.Images;

await ImagePdfWriter.WriteFileAsync(args.Skip(1), args[0],
    new ImagePdfOptions { Dpi = 72, RemoveJpegPhotoMetadata = true });
