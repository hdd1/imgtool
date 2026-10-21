using BitMiracle.LibTiff.Classic;
using ImgTool.Core;
using LibTiff = BitMiracle.LibTiff.Classic.Tiff;

namespace ImgTool.Tiff;

public static class TiffReader
{
    private const TiffTag ImageSourceData = (TiffTag)37724;

    public static ImageDocument Read(string path)
    {
        if (!File.Exists(path)) throw new UnsupportedImageException($"File not found: {path}");

        var errors = new CollectingErrorHandler();
        LibTiff.SetErrorHandler(errors);
        using var tif = LibTiff.Open(path, "r")
            ?? throw new UnsupportedImageException($"Not a TIFF file or cannot be opened: {path}. {errors.LastError}");

        var doc = new ImageDocument();
        int width = tif.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
        int height = tif.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
        int spp = tif.GetFieldDefaulted(TiffTag.SAMPLESPERPIXEL)[0].ToInt();
        int bps = tif.GetFieldDefaulted(TiffTag.BITSPERSAMPLE)[0].ToInt();
        var sampleFormat = (SampleFormat)tif.GetFieldDefaulted(TiffTag.SAMPLEFORMAT)[0].ToInt();
        var compression = (Compression)tif.GetFieldDefaulted(TiffTag.COMPRESSION)[0].ToInt();
        var planar = (PlanarConfig)tif.GetFieldDefaulted(TiffTag.PLANARCONFIG)[0].ToInt();
        var photometricField = tif.GetField(TiffTag.PHOTOMETRIC)
            ?? throw new UnsupportedImageException("TIFF has no Photometric tag.");
        var photometric = (Photometric)photometricField[0].ToInt();

        doc.Source.Compression = compression.ToString();
        doc.Source.Planar = planar == PlanarConfig.SEPARATE ? "separate" : "contig";
        doc.Source.Tiled = tif.IsTiled();
        doc.Source.Pages = tif.NumberOfDirectories();
        doc.Source.BigEndian = tif.IsBigEndian();

        if (bps is not (8 or 16))
            throw new UnsupportedImageException($"{bps} bits per sample is not supported (only 8 and 16).");
        if (sampleFormat is not SampleFormat.UINT)
            throw new UnsupportedImageException($"Sample format {sampleFormat} is not supported (only unsigned integer).");

        if (photometric == Photometric.YCBCR && compression == Compression.JPEG)
        {
            // Let the codec convert YCbCr to RGB for us.
            tif.SetField(TiffTag.JPEGCOLORMODE, JpegColorMode.RGB);
            photometric = Photometric.RGB;
        }

        (doc.ColorModel, doc.MinIsWhite) = photometric switch
        {
            Photometric.MINISBLACK => (ColorModel.Gray, false),
            Photometric.MINISWHITE => (ColorModel.Gray, true),
            Photometric.RGB => (ColorModel.Rgb, false),
            Photometric.SEPARATED => (ColorModel.Cmyk, false),
            _ => throw new UnsupportedImageException($"Photometric {photometric} is not supported (Gray, RGB and CMYK only).")
        };

        if (photometric == Photometric.SEPARATED)
        {
            var inkSet = (InkSet)tif.GetFieldDefaulted(TiffTag.INKSET)[0].ToInt();
            if (inkSet != InkSet.CMYK)
                throw new UnsupportedImageException("Separated TIFF with non-CMYK ink set is not supported.");
        }

        int colorCount = doc.ProcessChannelCount;
        if (spp < colorCount)
            throw new UnsupportedImageException($"{photometric} image has only {spp} samples per pixel.");

        if (doc.Source.Pages > 1)
            doc.Warn($"File has {doc.Source.Pages} pages; only the first one is processed.");

        var orientation = tif.GetField(TiffTag.ORIENTATION);
        if (orientation != null && orientation[0].ToInt() != (int)Orientation.TOPLEFT)
            doc.Warn($"Orientation tag {(Orientation)orientation[0].ToInt()} is ignored; pixels are processed as stored.");

        ReadResolution(tif, doc);
        ReadMetadata(tif, doc);
        ReadPixels(tif, doc, width, height, spp, bps, planar, errors);
        AssignChannels(tif, doc, spp, colorCount);
        return doc;
    }

    private static void ReadResolution(LibTiff tif, ImageDocument doc)
    {
        var xr = tif.GetField(TiffTag.XRESOLUTION);
        var yr = tif.GetField(TiffTag.YRESOLUTION);
        var unit = (ResUnit)tif.GetFieldDefaulted(TiffTag.RESOLUTIONUNIT)[0].ToInt();
        if (xr == null || unit == ResUnit.NONE) return;

        double x = xr[0].ToDouble();
        double y = yr?[0].ToDouble() ?? x;
        if (x <= 0 || y <= 0) return;
        // Pixels per centimeter are converted to dpi (same physical size); output is always in inches.
        if (unit == ResUnit.CENTIMETER)
        {
            x *= 2.54;
            y *= 2.54;
        }
        doc.Source.ResolutionUnit = unit == ResUnit.CENTIMETER ? "cm" : "inch";
        doc.DpiX = x;
        doc.DpiY = y;
        doc.HasDpi = true;
    }

    private static void ReadMetadata(LibTiff tif, ImageDocument doc)
    {
        doc.IccProfile = GetBytes(tif, TiffTag.ICCPROFILE);
        doc.Xmp = GetBytes(tif, TiffTag.XMLPACKET);
        var ps = GetBytes(tif, TiffTag.PHOTOSHOP);
        if (ps != null) doc.PhotoshopResources = PhotoshopResources.Parse(ps);

        try
        {
            // Layers are merged by design: the composite Photoshop stores in the main image is used
            // (it already includes effects and adjustment layers) and the layer data is not written.
            doc.Source.HasLayers = tif.GetField(ImageSourceData) != null;
        }
        catch
        {
            // Unknown tag handling differs between files; absence is the common case.
        }

        if (!doc.HasDpi && PhotoshopResources.ReadResolution(doc.PhotoshopResources) is { } psRes && psRes.X > 0)
        {
            (doc.DpiX, doc.DpiY) = psRes;
            doc.HasDpi = true;
        }
    }

    private static byte[]? GetBytes(LibTiff tif, TiffTag tag)
    {
        var f = tif.GetField(tag);
        if (f == null || f.Length < 2) return null;
        return f[1].ToByteArray();
    }

    private static void ReadPixels(LibTiff tif, ImageDocument doc, int width, int height, int spp, int bps,
        PlanarConfig planar, CollectingErrorHandler errors)
    {
        var planes = new Plane[spp];
        for (int s = 0; s < spp; s++) planes[s] = new Plane(width, height, bps);
        int bytes = bps / 8;
        bool separate = planar == PlanarConfig.SEPARATE && spp > 1;

        if (tif.IsTiled())
        {
            int tw = tif.GetField(TiffTag.TILEWIDTH)[0].ToInt();
            int th = tif.GetField(TiffTag.TILELENGTH)[0].ToInt();
            var buf = new byte[tif.TileSize()];
            int samplesInTile = separate ? 1 : spp;
            for (int pass = 0; pass < (separate ? spp : 1); pass++)
            for (int ty = 0; ty < height; ty += th)
            for (int tx = 0; tx < width; tx += tw)
            {
                if (tif.ReadTile(buf, 0, tx, ty, 0, (short)pass) < 0)
                    throw new UnsupportedImageException($"Failed to read tile at {tx},{ty}. {errors.LastError}");
                int cw = Math.Min(tw, width - tx), ch = Math.Min(th, height - ty);
                for (int row = 0; row < ch; row++)
                {
                    var src = buf.AsSpan(row * tw * samplesInTile * bytes);
                    if (separate)
                        src[..(cw * bytes)].CopyTo(planes[pass].Row(ty + row)[(tx * bytes)..]);
                    else
                        Deinterleave(src, planes, ty + row, tx, cw, spp, bytes);
                }
            }
        }
        else
        {
            var buf = new byte[tif.ScanlineSize()];
            if (separate)
            {
                for (int s = 0; s < spp; s++)
                for (int y = 0; y < height; y++)
                {
                    if (!tif.ReadScanline(buf, y, (short)s))
                        throw new UnsupportedImageException($"Failed to read row {y} of sample {s}. {errors.LastError}");
                    buf.AsSpan(0, width * bytes).CopyTo(planes[s].Row(y));
                }
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    if (!tif.ReadScanline(buf, y))
                        throw new UnsupportedImageException($"Failed to read row {y}. {errors.LastError}");
                    Deinterleave(buf, planes, y, 0, width, spp, bytes);
                }
            }
        }

        foreach (var p in planes) doc.Channels.Add(new Channel(ChannelKind.Extra, p));
    }

    private static void Deinterleave(ReadOnlySpan<byte> src, Plane[] planes, int y, int x0, int count, int spp, int bytes)
    {
        for (int s = 0; s < spp; s++)
        {
            var dst = planes[s].Row(y)[(x0 * bytes)..];
            if (bytes == 1)
                for (int x = 0; x < count; x++) dst[x] = src[x * spp + s];
            else
                for (int x = 0; x < count; x++)
                {
                    int si = (x * spp + s) * 2;
                    dst[x * 2] = src[si];
                    dst[x * 2 + 1] = src[si + 1];
                }
        }
    }

    private static void AssignChannels(LibTiff tif, ImageDocument doc, int spp, int colorCount)
    {
        ChannelKind[] process = doc.ColorModel switch
        {
            ColorModel.Gray => [ChannelKind.Gray],
            ColorModel.Rgb => [ChannelKind.Red, ChannelKind.Green, ChannelKind.Blue],
            _ => [ChannelKind.Cyan, ChannelKind.Magenta, ChannelKind.Yellow, ChannelKind.Black]
        };
        for (int i = 0; i < colorCount; i++)
        {
            doc.Channels[i].Kind = process[i];
            doc.Channels[i].Name = process[i].ToString();
        }

        var es = tif.GetField(TiffTag.EXTRASAMPLES);
        var extraTypes = es != null && es.Length > 1 ? es[1].ToShortArray() : [];
        var names = PhotoshopResources.ReadChannelNames(doc.PhotoshopResources);
        var display = PhotoshopResources.ReadDisplayInfo(doc.PhotoshopResources);
        int extraCount = spp - colorCount;
        bool IsAlpha(int extraIndex) => extraIndex < extraTypes.Length &&
            (ExtraSample)extraTypes[extraIndex] is ExtraSample.ASSOCALPHA or ExtraSample.UNASSALPHA;
        int alphaCount = Enumerable.Range(0, extraCount).Count(IsAlpha);

        // Photoshop lists the transparency channel in its channel lists too (e.g. "Transparency" +
        // spot names). Other writers may list only the non-alpha extras; detect by list length.
        int listed = Math.Max(names.Count, display.Count);
        bool alphaListed = alphaCount > 0 && listed >= extraCount;
        int entry = 0;

        for (int i = colorCount; i < spp; i++)
        {
            var ch = doc.Channels[i];
            int extraIndex = i - colorCount;
            bool alpha = IsAlpha(extraIndex);
            if (alpha)
            {
                ch.Kind = ChannelKind.Alpha;
                ch.AlphaAssociated = (ExtraSample)extraTypes[extraIndex] == ExtraSample.ASSOCALPHA;
                ch.Name = "Transparency";
                if (!alphaListed) continue;
            }
            else
            {
                ch.Kind = ChannelKind.Extra;
                ch.Name = $"Extra {extraIndex + 1}";
            }

            if (entry >= listed) continue;
            string? name = entry < names.Count ? names[entry] : null;
            var (color, kind) = entry < display.Count ? display[entry] : (null, -1);
            ch.PsListIndex = entry++;

            if (name != null) ch.Name = name;
            if (alpha) continue;
            ch.Color = color;
            if (kind >= 0) ch.Kind = kind == 2 ? ChannelKind.Spot : ChannelKind.Mask;
        }
    }
}

internal sealed class CollectingErrorHandler : TiffErrorHandler
{
    public string LastError { get; private set; } = "";

    public override void ErrorHandler(LibTiff tif, string method, string format, params object[] args) =>
        LastError = $"{method}: {string.Format(format, args)}";

    public override void ErrorHandlerExt(LibTiff tif, object clientData, string method, string format, params object[] args) =>
        LastError = $"{method}: {string.Format(format, args)}";

    // LibTiff warnings (unknown tags etc.) are noise for a CLI; suppress them.
    public override void WarningHandler(LibTiff tif, string method, string format, params object[] args) { }

    public override void WarningHandlerExt(LibTiff tif, object clientData, string method, string format, params object[] args) { }
}
