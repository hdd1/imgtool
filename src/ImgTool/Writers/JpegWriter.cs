using System.Text;
using BitMiracle.LibJpeg.Classic;
using ImgTool.Core;
using ImgTool.Tiff;

namespace ImgTool.Writers;

/// <summary>
/// JPEG encoder for Gray, RGB and CMYK (Adobe-style inverted CMYK, as written by Photoshop).
/// Embeds ICC profile (APP2) and resolution (JFIF density + Photoshop APP13 ResolutionInfo).
/// </summary>
public static class JpegWriter
{
    public static void Write(ImageDocument doc, string path, int quality)
    {
        int n = doc.ProcessChannelCount;
        if (doc.Channels.Count > n)
            doc.Warn($"JPEG output drops {doc.Channels.Count - n} extra channel(s) (spot/mask/alpha).");
        if (doc.BitDepth == 16) doc.Warn("JPEG output is 8 bit.");

        using var fs = File.Create(path);
        var cinfo = new jpeg_compress_struct(new jpeg_error_mgr());
        cinfo.jpeg_stdio_dest(fs);
        cinfo.Image_width = doc.Width;
        cinfo.Image_height = doc.Height;
        cinfo.Input_components = n;
        cinfo.In_color_space = doc.ColorModel switch
        {
            ColorModel.Gray => J_COLOR_SPACE.JCS_GRAYSCALE,
            ColorModel.Rgb => J_COLOR_SPACE.JCS_RGB,
            _ => J_COLOR_SPACE.JCS_CMYK
        };
        cinfo.jpeg_set_defaults();
        cinfo.jpeg_set_quality(quality, true);
        if (doc.HasDpi)
        {
            cinfo.Density_unit = DensityUnit.DotsInch;
            cinfo.X_density = (short)Math.Min(short.MaxValue, Math.Round(doc.DpiX));
            cinfo.Y_density = (short)Math.Min(short.MaxValue, Math.Round(doc.DpiY));
        }
        cinfo.jpeg_start_compress(true);

        if (doc.HasDpi) cinfo.jpeg_write_marker((int)JPEG_MARKER.APP0 + 13, PhotoshopApp13(doc));
        if (doc.IccProfile is { } icc) WriteIcc(cinfo, icc);

        var row = new byte[doc.Width * n];
        var rows = new[] { row };
        // Photoshop writes Adobe CMYK JPEGs inverted (255 = no ink); MinIsWhite gray must be inverted too.
        bool invert = doc.ColorModel == ColorModel.Cmyk || doc.MinIsWhite;
        for (int y = 0; y < doc.Height; y++)
        {
            for (int c = 0; c < n; c++)
            {
                var plane = doc.Channels[c].Plane;
                if (plane.BitDepth == 8)
                {
                    var src = plane.Row(y);
                    for (int x = 0; x < doc.Width; x++) row[x * n + c] = invert ? (byte)(255 - src[x]) : src[x];
                }
                else
                {
                    var src = plane.Row16(y);
                    for (int x = 0; x < doc.Width; x++)
                    {
                        byte v = (byte)((src[x] + 128) / 257);
                        row[x * n + c] = invert ? (byte)(255 - v) : v;
                    }
                }
            }
            cinfo.jpeg_write_scanlines(rows, 1);
        }
        cinfo.jpeg_finish_compress();
    }

    private static byte[] PhotoshopApp13(ImageDocument doc)
    {
        var existing = doc.PhotoshopResources.FirstOrDefault(r => r.Id == PhotoshopResources.ResolutionInfo);
        var data = existing is { Data.Length: >= 16 }
            ? PhotoshopResources.UpdateResolution(existing.Data, doc.DpiX, doc.DpiY)
            // hRes, unit=ppi, width unit=inches, vRes, unit=ppi, height unit=inches
            : PhotoshopResources.UpdateResolution([0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 1, 0, 1], doc.DpiX, doc.DpiY);
        var block = PhotoshopResources.Serialize([new PhotoshopResource(PhotoshopResources.ResolutionInfo, "", data)]);
        return [.. Encoding.ASCII.GetBytes("Photoshop 3.0\0"), .. block];
    }

    private static void WriteIcc(jpeg_compress_struct cinfo, byte[] icc)
    {
        const int maxChunk = 65519;
        int count = (icc.Length + maxChunk - 1) / maxChunk;
        for (int i = 0; i < count; i++)
        {
            int len = Math.Min(maxChunk, icc.Length - i * maxChunk);
            var marker = new byte[14 + len];
            Encoding.ASCII.GetBytes("ICC_PROFILE\0").CopyTo(marker, 0);
            marker[12] = (byte)(i + 1);
            marker[13] = (byte)count;
            Array.Copy(icc, i * maxChunk, marker, 14, len);
            cinfo.jpeg_write_marker((int)JPEG_MARKER.APP0 + 2, marker);
        }
    }
}
