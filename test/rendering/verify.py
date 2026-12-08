"""Render the public API's output and check each source pixel against the rendered PDF."""
from pathlib import Path
import subprocess
import tempfile

from PIL import Image, ImageOps

HERE = Path(__file__).resolve().parent
FIXTURES = HERE.parent / "Soenneker.Pdfs.Images.Tests" / "Fixtures"


def expected_pixels(path):
    with Image.open(path) as source:
        if path.name == "gray16.png":
            gray = bytes(round(source.getpixel((x, y)) * 255 / 65535)
                         for y in range(source.height) for x in range(source.width))
            return Image.frombytes("L", source.size, gray).convert("RGB")
        rgba = ImageOps.exif_transpose(source).convert("RGBA")
        background = Image.new("RGBA", rgba.size, "white")
        background.alpha_composite(rgba)
        return background.convert("RGB")


with tempfile.TemporaryDirectory() as directory:
    work = Path(directory)
    inputs = sorted(FIXTURES.glob("*.png"))
    with Image.open(FIXTURES / "rotated.jpg") as jpeg:
        for orientation in range(1, 9):
            metadata = jpeg.getexif()
            metadata[274] = orientation
            path = work / f"orientation-{orientation}.jpg"
            jpeg.save(path, quality=96, subsampling=0, progressive=True, exif=metadata)
            inputs.append(path)

    pdf = work / "pages.pdf"
    subprocess.run(["dotnet", "run", "--file", HERE / "Convert.cs", "--", pdf, *inputs], check=True)
    subprocess.run(["pdftoppm", "-r", "288", "-png", pdf, work / "page"], check=True)
    rendered = sorted(work.glob("page-*.png"), key=lambda path: int(path.stem.split("-")[-1]))
    assert len(rendered) == len(inputs)
    for source, page in zip(inputs, rendered):
        expected = expected_pixels(source)
        with Image.open(page) as image:
            actual = image.convert("RGB")
        assert actual.size == (expected.width * 4, expected.height * 4), source.name
        for y in range(expected.height):
            for x in range(expected.width):
                reference = expected.getpixel((x, y))
                sample = actual.getpixel((4 * x + 2, 4 * y + 2))
                assert max(abs(a - b) for a, b in zip(reference, sample)) <= 2, (source.name, x, y, reference, sample)
    print(f"Verified {len(rendered)} rendered pages.")
