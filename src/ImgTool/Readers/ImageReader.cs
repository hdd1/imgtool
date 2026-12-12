using ImgTool.Core;
using ImgTool.Tiff;

namespace ImgTool.Readers;

/// <summary>Picks the decoder by file content (not by extension): TIFF, PNG or JPEG.</summary>
public static class ImageReader
{
    public static ImageDocument Read(string path)
    {
        if (!File.Exists(path)) throw new UnsupportedImageException($"File not found: {path}");

        Span<byte> header = stackalloc byte[8];
        int n;
        using (var fs = File.OpenRead(path)) n = fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        header = header[..n];

        if (PngReader.IsPng(header)) return PngReader.Read(path);
        if (JpegReader.IsJpeg(header)) return JpegReader.Read(path);
        if (IsTiff(header)) return TiffReader.Read(path);
        throw new UnsupportedImageException($"Unknown file format: {path}. Supported input: TIFF, PNG, JPEG.");
    }

    private static bool IsTiff(ReadOnlySpan<byte> h) =>
        h.Length >= 4 && ((h[0] == 'I' && h[1] == 'I' && h[2] is 42 or 43 && h[3] == 0)
                          || (h[0] == 'M' && h[1] == 'M' && h[2] == 0 && h[3] is 42 or 43));
}
