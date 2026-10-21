using BitMiracle.LibTiff.Classic;
using ImgTool.Core;
using ImgTool.Tiff;
using LibTiff = BitMiracle.LibTiff.Classic.Tiff;

namespace ImgTool.Tests;

public sealed record TiffSpec
{
    public int Width { get; init; } = 37;
    public int Height { get; init; } = 23;
    public int Bps { get; init; } = 8;
    public Photometric Photometric { get; init; } = Photometric.SEPARATED;
    public int SpotCount { get; init; } = 2;
    public bool Separate { get; init; }
    public Compression Compression { get; init; } = Compression.LZW;
    public bool BigEndian { get; init; }
    public bool Tiled { get; init; }
    public bool PhotoshopResources { get; init; } = true;
    public double Dpi { get; init; } = 300;

    /// <summary>Store the resolution as pixels per centimeter (the value is still given as dpi).</summary>
    public bool ResolutionInCm { get; init; }

    /// <summary>Add a transparency channel like Photoshop does: first extra sample, listed in the channel lists.</summary>
    public ExtraSample? Alpha { get; init; }
    public Func<int, int, int, int>? Pixel { get; init; }
}

/// <summary>Builds synthetic TIFFs directly with LibTiff.Net, independent of imgtool's writer.</summary>
public static class TestImages
{
    public static readonly byte[] FakeIcc = MakeFakeIcc();

    public static string[] SpotNames => ["PANTONE 485 C", "Лак выборочный"];

    public const string TransparencyName = "Прозрачность";

    public static ChannelColor[] SpotColors =>
    [
        new(7, [5400, unchecked((ushort)(short)8100), 7000, 0], 100),
        new(2, [65535, 0, 65535, 65535], 50) // CMYK 0/100/0/0 (inverted storage)
    ];

    public static int ColorCount(Photometric p) => p switch
    {
        Photometric.SEPARATED => 4,
        Photometric.RGB => 3,
        _ => 1
    };

    /// <summary>Deterministic test pattern, distinct per channel.</summary>
    public static int Pattern(int x, int y, int s, int bps) => bps == 8
        ? (x * 7 + y * 13 + s * 31) % 256
        : (x * 7 + y * 13 + s * 31) * 97 % 65536;

    public static string Create(string dir, TiffSpec spec, string name = "in.tif")
    {
        var path = Path.Combine(dir, name);
        int colors = ColorCount(spec.Photometric);
        int alphas = spec.Alpha != null ? 1 : 0;
        int spp = colors + alphas + spec.SpotCount;
        int bytes = spec.Bps / 8;
        var pixel = spec.Pixel ?? ((x, y, s) => Pattern(x, y, s, spec.Bps));

        using var tif = LibTiff.Open(path, spec.BigEndian ? "wb" : "wl")!;
        tif.SetField(TiffTag.IMAGEWIDTH, spec.Width);
        tif.SetField(TiffTag.IMAGELENGTH, spec.Height);
        tif.SetField(TiffTag.BITSPERSAMPLE, spec.Bps);
        tif.SetField(TiffTag.SAMPLESPERPIXEL, spp);
        tif.SetField(TiffTag.PHOTOMETRIC, spec.Photometric);
        tif.SetField(TiffTag.PLANARCONFIG, spec.Separate ? PlanarConfig.SEPARATE : PlanarConfig.CONTIG);
        tif.SetField(TiffTag.COMPRESSION, spec.Compression);
        // LibTiff.Net writes broken 16-bit big-endian data with a predictor (reading such files works,
        // see HandmadeTiffTests), so big-endian fixtures are written without it.
        if (spec.Compression is Compression.LZW or Compression.ADOBE_DEFLATE && !spec.BigEndian)
            tif.SetField(TiffTag.PREDICTOR, Predictor.HORIZONTAL);
        if (spec.Photometric == Photometric.SEPARATED) tif.SetField(TiffTag.INKSET, InkSet.CMYK);
        if (spp > colors)
        {
            var extra = new short[spp - colors];
            if (spec.Alpha is { } a) extra[0] = (short)a;
            tif.SetField(TiffTag.EXTRASAMPLES, extra.Length, extra);
        }
        double res = spec.ResolutionInCm ? spec.Dpi / 2.54 : spec.Dpi;
        tif.SetField(TiffTag.XRESOLUTION, res);
        tif.SetField(TiffTag.YRESOLUTION, res);
        tif.SetField(TiffTag.RESOLUTIONUNIT, spec.ResolutionInCm ? ResUnit.CENTIMETER : ResUnit.INCH);
        tif.SetField(TiffTag.ICCPROFILE, FakeIcc.Length, FakeIcc);
        tif.SetField(TiffTag.XMLPACKET, Xmp(spec).Length, Xmp(spec));

        if (spec.PhotoshopResources)
        {
            var ps = ImgTool.Tiff.PhotoshopResources.Serialize(BuildResources(spec));
            tif.SetField(TiffTag.PHOTOSHOP, ps.Length, ps);
        }

        int planes = spec.Separate ? spp : 1;
        int perPixel = spec.Separate ? 1 : spp;
        if (spec.Tiled)
        {
            const int t = 16;
            tif.SetField(TiffTag.TILEWIDTH, t);
            tif.SetField(TiffTag.TILELENGTH, t);
            var buf = new byte[t * t * perPixel * bytes];
            for (int p = 0; p < planes; p++)
            for (int ty = 0; ty < spec.Height; ty += t)
            for (int tx = 0; tx < spec.Width; tx += t)
            {
                Array.Clear(buf);
                for (int y = 0; y < t && ty + y < spec.Height; y++)
                for (int x = 0; x < t && tx + x < spec.Width; x++)
                for (int s = 0; s < perPixel; s++)
                    Put(buf, (y * t + x) * perPixel + s, pixel(tx + x, ty + y, spec.Separate ? p : s), bytes);
                tif.WriteTile(buf, tx, ty, 0, (short)p);
            }
        }
        else
        {
            tif.SetField(TiffTag.ROWSPERSTRIP, 5);
            var buf = new byte[spec.Width * perPixel * bytes];
            for (int p = 0; p < planes; p++)
            for (int y = 0; y < spec.Height; y++)
            {
                for (int x = 0; x < spec.Width; x++)
                for (int s = 0; s < perPixel; s++)
                    Put(buf, x * perPixel + s, pixel(x, y, spec.Separate ? p : s), bytes);
                tif.WriteScanline(buf, y, (short)p);
            }
        }
        return path;
    }

    private static void Put(byte[] buf, int index, int value, int bytes)
    {
        if (bytes == 1) buf[index] = (byte)value;
        else BitConverter.TryWriteBytes(buf.AsSpan(index * 2), (ushort)value); // libtiff expects host order
    }

    public static List<PhotoshopResource> BuildResources(TiffSpec spec)
    {
        var res = new List<PhotoshopResource>
        {
            new(Tiff.PhotoshopResources.ResolutionInfo, "",
                Tiff.PhotoshopResources.UpdateResolution([0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 1, 0, 1], spec.Dpi, spec.Dpi)),
            new(Tiff.PhotoshopResources.Thumbnail, "", [1, 2, 3, 4]),
            new(Tiff.PhotoshopResources.GridAndGuides, "", [0, 0, 0, 1]),
            new(2000, "Path 1", new byte[26 * 3]),
            new(0x0421, "", [9, 8, 7]), // version info: must be preserved untouched
        };
        if (spec.ResolutionInCm) res[0].Data[5] = res[0].Data[13] = 2; // display unit: pixels/cm
        var names = SpotNames.Take(spec.SpotCount).ToList();
        var display = SpotColors.Take(spec.SpotCount).Select(c => (c, 2)).ToList();
        if (spec.Alpha != null)
        {
            names.Insert(0, TransparencyName);
            display.Insert(0, (new ChannelColor(0, [65535, 0, 0, 0], 100), 1));
        }
        if (names.Count > 0)
        {
            res.Add(new(Tiff.PhotoshopResources.UnicodeAlphaNames, "", Tiff.PhotoshopResources.BuildUnicodeNames(names)));
            res.Add(new(Tiff.PhotoshopResources.DisplayInfo, "", Tiff.PhotoshopResources.BuildDisplayInfo(display)));
            res.Add(new(Tiff.PhotoshopResources.ChannelIds, "",
                names.SelectMany((_, i) => new byte[] { 0, 0, 0, (byte)(10 + i) }).ToArray()));
        }
        return res;
    }

    private static byte[] Xmp(TiffSpec spec) => System.Text.Encoding.UTF8.GetBytes($"""
        <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
        <rdf:Description xmlns:tiff="http://ns.adobe.com/tiff/1.0/" xmlns:exif="http://ns.adobe.com/exif/1.0/"
          tiff:ImageWidth="{spec.Width}" tiff:XResolution="{spec.Dpi * 10000}/10000" exif:PixelXDimension="{spec.Width}">
          <tiff:ImageLength>{spec.Height}</tiff:ImageLength>
          <tiff:BitsPerSample><rdf:Seq><rdf:li>{spec.Bps}</rdf:li><rdf:li>{spec.Bps}</rdf:li></rdf:Seq></tiff:BitsPerSample>
        </rdf:Description></rdf:RDF></x:xmpmeta>
        """);

    private static byte[] MakeFakeIcc()
    {
        // Header + one 'desc' tag (v2 textDescriptionType) - enough for the info command.
        var desc = "Test Coated FOGRA39\0"u8.ToArray();
        var icc = new byte[132 + 12 + 12 + desc.Length];
        "CMYK"u8.CopyTo(icc.AsSpan(16));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(0), (uint)icc.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(128), 1);
        "desc"u8.CopyTo(icc.AsSpan(132));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(136), 144);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(140), (uint)(12 + desc.Length));
        "desc"u8.CopyTo(icc.AsSpan(144));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(152), (uint)desc.Length);
        desc.CopyTo(icc.AsSpan(156));
        return icc;
    }

    public static int Value(Plane p, int x, int y) => p.BitDepth == 8 ? p.Row(y)[x] : p.Row16(y)[x];
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("imgtool-test-").FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }
}
