using System.Reflection;
using BitMiracle.LibTiff.Classic;
using ImgTool.Core;
using LibTiff = BitMiracle.LibTiff.Classic.Tiff;

namespace ImgTool.Tiff;

public enum TiffCompression { None, Lzw, Zip }

public static class TiffWriter
{
    public static TiffCompression ParseCompression(string name) => name.ToLowerInvariant() switch
    {
        "none" or "uncompressed" => TiffCompression.None,
        "lzw" => TiffCompression.Lzw,
        "zip" or "deflate" => TiffCompression.Zip,
        _ => throw new UsageException($"Unknown TIFF compression '{name}'. Use lzw, zip or none.")
    };

    public static void Write(ImageDocument doc, string path, TiffCompression compression)
    {
        int width = doc.Width, height = doc.Height, spp = doc.Channels.Count, bps = doc.BitDepth;
        int bytes = bps / 8;

        // Classic TIFF is limited to 4 GB; switch to BigTIFF only when really needed.
        // Always little-endian: LibTiff.Net corrupts 16-bit big-endian data written with a predictor.
        long rawSize = (long)width * height * spp * bytes;
        string mode = rawSize > 3_500_000_000L ? "w8l" : "wl";
        if (mode.StartsWith("w8")) doc.Warn("Output is larger than 3.5 GB and is written as BigTIFF.");

        var errors = new CollectingErrorHandler();
        LibTiff.SetErrorHandler(errors);
        using (var tif = LibTiff.Open(path, mode)
            ?? throw new IOException($"Cannot create output file {path}. {errors.LastError}"))
        {
            tif.SetField(TiffTag.IMAGEWIDTH, width);
            tif.SetField(TiffTag.IMAGELENGTH, height);
            tif.SetField(TiffTag.BITSPERSAMPLE, bps);
            tif.SetField(TiffTag.SAMPLESPERPIXEL, spp);
            tif.SetField(TiffTag.SAMPLEFORMAT, SampleFormat.UINT);
            tif.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
            tif.SetField(TiffTag.ORIENTATION, Orientation.TOPLEFT);
            tif.SetField(TiffTag.PHOTOMETRIC, doc.ColorModel switch
            {
                ColorModel.Gray => doc.MinIsWhite ? Photometric.MINISWHITE : Photometric.MINISBLACK,
                ColorModel.Rgb => Photometric.RGB,
                _ => Photometric.SEPARATED
            });
            if (doc.ColorModel == ColorModel.Cmyk) tif.SetField(TiffTag.INKSET, InkSet.CMYK);

            switch (compression)
            {
                case TiffCompression.Lzw:
                    tif.SetField(TiffTag.COMPRESSION, Compression.LZW);
                    tif.SetField(TiffTag.PREDICTOR, Predictor.HORIZONTAL);
                    break;
                case TiffCompression.Zip:
                    tif.SetField(TiffTag.COMPRESSION, Compression.ADOBE_DEFLATE);
                    tif.SetField(TiffTag.PREDICTOR, Predictor.HORIZONTAL);
                    break;
                default:
                    tif.SetField(TiffTag.COMPRESSION, Compression.NONE);
                    break;
            }

            int rowBytes = width * spp * bytes;
            tif.SetField(TiffTag.ROWSPERSTRIP, Math.Max(1, Math.Min(height, 256 * 1024 / rowBytes)));

            var extra = doc.Channels.Skip(doc.ProcessChannelCount).Select(c => c.Kind == ChannelKind.Alpha
                ? (short)(c.AlphaAssociated ? ExtraSample.ASSOCALPHA : ExtraSample.UNASSALPHA)
                : (short)ExtraSample.UNSPECIFIED).ToArray();
            if (extra.Length > 0) tif.SetField(TiffTag.EXTRASAMPLES, extra.Length, extra);

            if (doc.HasDpi)
            {
                tif.SetField(TiffTag.XRESOLUTION, doc.DpiX);
                tif.SetField(TiffTag.YRESOLUTION, doc.DpiY);
                tif.SetField(TiffTag.RESOLUTIONUNIT, ResUnit.INCH);
            }

            if (doc.IccProfile is { Length: > 0 } icc) tif.SetField(TiffTag.ICCPROFILE, icc.Length, icc);

            var resources = PhotoshopResources.PrepareForWrite(doc);
            if (resources.Count > 0)
            {
                var ps = PhotoshopResources.Serialize(resources);
                tif.SetField(TiffTag.PHOTOSHOP, ps.Length, ps);
            }

            if (doc.Xmp is { Length: > 0 })
            {
                var xmp = XmpPatcher.Patch(doc.Xmp, doc);
                tif.SetField(TiffTag.XMLPACKET, xmp.Length, xmp);
            }

            var version = typeof(TiffWriter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            tif.SetField(TiffTag.SOFTWARE, $"imgtool {version?.Split('+')[0]}");

            var buf = new byte[rowBytes];
            for (int y = 0; y < height; y++)
            {
                for (int s = 0; s < spp; s++)
                {
                    var src = doc.Channels[s].Plane.Row(y);
                    if (bytes == 1)
                        for (int x = 0; x < width; x++) buf[x * spp + s] = src[x];
                    else
                        for (int x = 0; x < width; x++)
                        {
                            int di = (x * spp + s) * 2;
                            buf[di] = src[x * 2];
                            buf[di + 1] = src[x * 2 + 1];
                        }
                }
                if (!tif.WriteScanline(buf, y))
                    throw new IOException($"Failed to write row {y}. {errors.LastError}");
            }
        }
    }
}
