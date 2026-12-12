using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ImgTool.Core;
using ImgTool.Readers;
using ImgTool.Writers;

namespace ImgTool.Tests;

/// <summary>
/// Minimal independent PNG encoder for tests: every color type and bit depth, Adam7, all five
/// filter types (cycled per row), optional PLTE/tRNS/pHYs/iCCP. Samples are given at native depth.
/// </summary>
public sealed record PngSpec
{
    public int Width { get; init; } = 13;
    public int Height { get; init; } = 11;
    public int ColorType { get; init; } = 6;
    public int BitDepth { get; init; } = 8;
    public bool Interlaced { get; init; }
    public byte[]? Palette { get; init; }
    public byte[]? Trns { get; init; }
    public double? Dpi { get; init; }
    public byte[]? Icc { get; init; }
    public Func<int, int, int, int>? Sample { get; init; }

    public int Samples => ColorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };
    public int Max => (1 << BitDepth) - 1;

    /// <summary>Default pattern: distinct value per (x, y, sample), within the sample range.</summary>
    public int ValueAt(int x, int y, int s) =>
        Sample?.Invoke(x, y, s) ?? (ColorType == 3 ? (x + y) % (Palette!.Length / 3) : (x * 7 + y * 13 + s * 29) * 997 % (Max + 1));
}

public static class PngFactory
{
    private static readonly (int X, int Y, int Dx, int Dy)[] Adam7 =
        [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    public static string Create(string dir, PngSpec spec, string name = "in.png")
    {
        var path = Path.Combine(dir, name);
        using var fs = File.Create(path);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, spec.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), spec.Height);
        ihdr[8] = (byte)spec.BitDepth;
        ihdr[9] = (byte)spec.ColorType;
        ihdr[12] = (byte)(spec.Interlaced ? 1 : 0);
        Chunk(fs, "IHDR", ihdr);
        if (spec.Dpi is { } dpi)
        {
            var phys = new byte[9];
            BinaryPrimitives.WriteUInt32BigEndian(phys, (uint)Math.Round(dpi / 0.0254));
            BinaryPrimitives.WriteUInt32BigEndian(phys.AsSpan(4), (uint)Math.Round(dpi / 0.0254));
            phys[8] = 1;
            Chunk(fs, "pHYs", phys);
        }
        if (spec.Icc is { } icc) Chunk(fs, "iCCP", [.. "ICC\0\0"u8, .. Deflate(icc)]);
        Chunk(fs, "tEXt", [.. "Software\0test"u8]);
        if (spec.Palette != null) Chunk(fs, "PLTE", spec.Palette);
        if (spec.Trns != null) Chunk(fs, "tRNS", spec.Trns);

        var raw = new MemoryStream();
        int filterCounter = 0;
        if (!spec.Interlaced) Pass(raw, spec, 0, 0, 1, 1, spec.Width, spec.Height, ref filterCounter);
        else
            foreach (var (sx, sy, dx, dy) in Adam7)
            {
                int pw = (spec.Width - sx + dx - 1) / dx, ph = (spec.Height - sy + dy - 1) / dy;
                if (pw > 0 && ph > 0) Pass(raw, spec, sx, sy, dx, dy, pw, ph, ref filterCounter);
            }
        var data = Deflate(raw.ToArray());
        // Split IDAT in two chunks to exercise concatenation.
        int half = data.Length / 2;
        Chunk(fs, "IDAT", data[..half]);
        Chunk(fs, "IDAT", data[half..]);
        Chunk(fs, "IEND", []);
        return path;
    }

    private static void Pass(Stream raw, PngSpec spec, int sx, int sy, int dx, int dy, int pw, int ph, ref int filterCounter)
    {
        int bits = spec.Samples * spec.BitDepth;
        int rowBytes = (pw * bits + 7) / 8, bpp = Math.Max(1, bits / 8);
        var prev = new byte[rowBytes];
        for (int j = 0; j < ph; j++)
        {
            var row = new byte[rowBytes];
            for (int i = 0; i < pw; i++)
                for (int s = 0; s < spec.Samples; s++)
                {
                    int v = spec.ValueAt(sx + i * dx, sy + j * dy, s);
                    int idx = i * spec.Samples + s;
                    if (spec.BitDepth == 16) BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(idx * 2), (ushort)v);
                    else if (spec.BitDepth == 8) row[idx] = (byte)v;
                    else
                    {
                        int bit = idx * spec.BitDepth;
                        row[bit >> 3] |= (byte)(v << (8 - spec.BitDepth - (bit & 7)));
                    }
                }
            int f = filterCounter++ % 5;
            raw.WriteByte((byte)f);
            var outRow = new byte[rowBytes];
            for (int k = 0; k < rowBytes; k++)
            {
                int a = k >= bpp ? row[k - bpp] : 0, b = prev[k], c = k >= bpp ? prev[k - bpp] : 0;
                int pred = f switch
                {
                    0 => 0, 1 => a, 2 => b, 3 => (a + b) >> 1,
                    _ => Paeth(a, b, c)
                };
                outRow[k] = (byte)(row[k] - pred);
            }
            raw.Write(outRow);
            prev = row;
        }
    }

    private static uint Crc(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFF;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte[] Deflate(byte[] data)
    {
        var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc([.. t, .. data]));
        s.Write(crc);
    }
}

public class PngInputTests
{
    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = App.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private static int V(Plane p, int x, int y) => TestImages.Value(p, x, y);

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(0, 2, true)]
    [InlineData(0, 4, false)]
    [InlineData(0, 8, true)]
    [InlineData(0, 16, false)]
    [InlineData(2, 8, false)]
    [InlineData(2, 16, true)]
    [InlineData(4, 8, true)]
    [InlineData(4, 16, false)]
    [InlineData(6, 8, false)]
    [InlineData(6, 8, true)]
    [InlineData(6, 16, true)]
    public void Decodes_every_color_type_and_depth(int colorType, int bitDepth, bool interlaced)
    {
        using var dir = new TempDir();
        var spec = new PngSpec { ColorType = colorType, BitDepth = bitDepth, Interlaced = interlaced };
        var doc = PngReader.Read(PngFactory.Create(dir.Path, spec));

        bool gray = colorType is 0 or 4;
        bool alpha = colorType is 4 or 6;
        Assert.Equal("PNG", doc.Source.Format);
        Assert.Equal(gray ? ColorModel.Gray : ColorModel.Rgb, doc.ColorModel);
        Assert.Equal(spec.Samples, doc.Channels.Count);
        Assert.Equal(alpha, doc.Alpha != null);
        Assert.False(doc.Alpha?.AlphaAssociated ?? false);
        Assert.Equal(bitDepth == 16 ? 16 : 8, doc.BitDepth);
        Assert.Equal((13, 11), (doc.Width, doc.Height));

        for (int y = 0; y < spec.Height; y++)
            for (int x = 0; x < spec.Width; x++)
                for (int s = 0; s < spec.Samples; s++)
                {
                    int expected = spec.ValueAt(x, y, s);
                    if (bitDepth < 8) expected = expected * 255 / spec.Max;
                    Assert.Equal(expected, V(doc.Channels[s].Plane, x, y));
                }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(4, false)]
    [InlineData(8, true)]
    public void Palette_becomes_rgb_with_alpha_from_trns(int bitDepth, bool interlaced)
    {
        using var dir = new TempDir();
        int entries = Math.Min(1 << bitDepth, 5);
        var palette = Enumerable.Range(0, entries).SelectMany(i => new[] { (byte)(i * 50), (byte)(255 - i * 40), (byte)(i * 17 + 3) }).ToArray();
        var trns = new byte[] { 0, 128 }; // entry 0 transparent, 1 half, the rest opaque
        var spec = new PngSpec { ColorType = 3, BitDepth = bitDepth, Interlaced = interlaced, Palette = palette, Trns = trns };
        var doc = PngReader.Read(PngFactory.Create(dir.Path, spec));

        Assert.Equal(ColorModel.Rgb, doc.ColorModel);
        Assert.Equal(4, doc.Channels.Count);
        Assert.NotNull(doc.Alpha);
        for (int y = 0; y < spec.Height; y++)
            for (int x = 0; x < spec.Width; x++)
            {
                int i = spec.ValueAt(x, y, 0);
                for (int c = 0; c < 3; c++) Assert.Equal(palette[i * 3 + c], V(doc.Channels[c].Plane, x, y));
                Assert.Equal(i < trns.Length ? trns[i] : 255, V(doc.Channels[3].Plane, x, y));
            }
    }

    [Fact]
    public void Palette_without_transparency_has_no_alpha()
    {
        using var dir = new TempDir();
        var spec = new PngSpec { ColorType = 3, BitDepth = 8, Palette = [10, 20, 30, 40, 50, 60], Trns = [255, 255] };
        var doc = PngReader.Read(PngFactory.Create(dir.Path, spec));
        Assert.Equal(3, doc.Channels.Count);
        Assert.Null(doc.Alpha);
    }

    [Fact]
    public void Trns_color_key_makes_matching_pixels_transparent()
    {
        using var dir = new TempDir();
        // Gray 16 bit, key 1000.
        var gray = new PngSpec { ColorType = 0, BitDepth = 16, Trns = [0x03, 0xE8], Sample = (x, _, _) => x == 0 ? 1000 : 2000 };
        var g = PngReader.Read(PngFactory.Create(dir.Path, gray, "g.png"));
        Assert.Equal(2, g.Channels.Count);
        Assert.Equal(0, V(g.Alpha!.Plane, 0, 3));
        Assert.Equal(65535, V(g.Alpha!.Plane, 1, 3));

        // RGB 8 bit, key (1,2,3).
        var rgb = new PngSpec { ColorType = 2, BitDepth = 8, Trns = [0, 1, 0, 2, 0, 3], Sample = (x, _, s) => x == 2 ? s + 1 : 200 };
        var r = PngReader.Read(PngFactory.Create(dir.Path, rgb, "rgb.png"));
        Assert.Equal(4, r.Channels.Count);
        Assert.Equal(0, V(r.Alpha!.Plane, 2, 5));
        Assert.Equal(255, V(r.Alpha!.Plane, 3, 5));
    }

    [Fact]
    public void Reads_resolution_and_icc()
    {
        using var dir = new TempDir();
        var icc = new byte[200];
        "RGB "u8.CopyTo(icc.AsSpan(16));
        var doc = PngReader.Read(PngFactory.Create(dir.Path, new PngSpec { Dpi = 300, Icc = icc }));
        Assert.True(doc.HasDpi);
        Assert.Equal(300, doc.DpiX, 1);
        Assert.Equal(300, doc.DpiY, 1);
        Assert.Equal(icc, doc.IccProfile);
    }

    [Fact]
    public void Roundtrips_through_own_png_writer()
    {
        using var dir = new TempDir();
        var src = PngReader.Read(PngFactory.Create(dir.Path, new PngSpec { BitDepth = 16, Dpi = 150 }));
        PngWriter.Write(src, dir.File("rt.png"));
        var back = PngReader.Read(dir.File("rt.png"));
        Assert.Equal(src.Channels.Count, back.Channels.Count);
        for (int c = 0; c < src.Channels.Count; c++) Assert.Equal(src.Channels[c].Plane.Data, back.Channels[c].Plane.Data);
        Assert.Equal(150, back.DpiX, 1);
    }

    [Fact]
    public void Switch_scenario_resize_exact_to_20x20_png()
    {
        using var dir = new TempDir();
        var input = PngFactory.Create(dir.Path, new PngSpec { Width = 97, Height = 41, ColorType = 6, BitDepth = 8, Interlaced = true });
        var output = dir.File("out.png");

        var (code, stdout, err) = Run(input, "-o", output, "--resize", "20x20", "--exact");

        Assert.True(code == 0, err);
        Assert.Contains("OK out.png 20x20 RGB+alpha 8-bit", stdout);
        var back = PngReader.Read(output);
        Assert.Equal((20, 20, 4), (back.Width, back.Height, back.Channels.Count));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public void Switch_scenario_with_flatten_puts_transparency_on_white()
    {
        using var dir = new TempDir();
        // Left column opaque red, the rest fully transparent.
        var input = PngFactory.Create(dir.Path, new PngSpec
        {
            Width = 40, Height = 40, ColorType = 6,
            Sample = (x, _, s) => s == 3 ? (x < 20 ? 255 : 0) : (s == 0 ? 255 : 0)
        });
        var output = dir.File("out.png");

        Assert.Equal(0, Run(input, "-o", output, "--resize", "20x20", "--exact", "--flatten").Code);
        var back = PngReader.Read(output);
        Assert.Equal(3, back.Channels.Count);
        Assert.Equal([255, 0, 0], Enumerable.Range(0, 3).Select(c => V(back.Channels[c].Plane, 2, 10)));
        Assert.Equal([255, 255, 255], Enumerable.Range(0, 3).Select(c => V(back.Channels[c].Plane, 17, 10)));
    }

    [Fact]
    public void Resize_with_straight_alpha_has_no_dark_fringe()
    {
        using var dir = new TempDir();
        // Opaque white square on transparent black: classic halo source when alpha is not premultiplied.
        var input = PngFactory.Create(dir.Path, new PngSpec
        {
            Width = 64, Height = 64, ColorType = 6,
            Sample = (x, y, s) => x is >= 16 and < 48 && y is >= 16 and < 48 ? 255 : 0
        });
        var output = dir.File("out.png");
        Assert.Equal(0, Run(input, "-o", output, "--resize", "20x20", "--exact").Code);

        var back = PngReader.Read(output);
        var a = back.Alpha!.Plane;
        int visible = 0;
        for (int y = 0; y < 20; y++)
            for (int x = 0; x < 20; x++)
            {
                if (V(a, x, y) < 8) continue;
                visible++;
                for (int c = 0; c < 3; c++) Assert.True(V(back.Channels[c].Plane, x, y) >= 250, $"dark fringe at {x},{y}");
            }
        Assert.True(visible > 30);
    }

    [Fact]
    public void Png_can_be_written_as_tiff_and_jpeg()
    {
        using var dir = new TempDir();
        var input = PngFactory.Create(dir.Path, new PngSpec { ColorType = 3, BitDepth = 4, Palette = [0, 0, 0, 255, 255, 255, 9, 99, 199], Dpi = 300 });
        Assert.Equal(0, Run(input, "-o", dir.File("o.tif")).Code);
        var tif = Tiff.TiffReader.Read(dir.File("o.tif"));
        Assert.Equal(ColorModel.Rgb, tif.ColorModel);
        Assert.Equal(300, tif.DpiX, 1);
        Assert.Equal(0, Run(input, "-o", dir.File("o.jpg")).Code);
        Assert.Equal(0, Run("info", input).Code);
        Assert.Contains("format: PNG", Run("info", input).Out);
    }

    [Fact]
    public void Broken_png_is_reported_as_unsupported()
    {
        using var dir = new TempDir();
        var good = File.ReadAllBytes(PngFactory.Create(dir.Path, new PngSpec()));
        File.WriteAllBytes(dir.File("cut.png"), good[..(good.Length / 2)]);
        var (code, _, err) = Run(dir.File("cut.png"), "-o", dir.File("x.png"));
        Assert.Equal(App.ExitUnsupported, code);
        Assert.Contains("PNG", err);

        File.WriteAllBytes(dir.File("junk.png"), "hello world"u8.ToArray());
        Assert.Equal(App.ExitUnsupported, Run(dir.File("junk.png"), "-o", dir.File("y.png")).Code);
    }
}

public class JpegInputTests
{
    [Theory]
    [InlineData(ColorModel.Gray)]
    [InlineData(ColorModel.Rgb)]
    [InlineData(ColorModel.Cmyk)]
    public void Reads_jpeg_written_by_own_writer(ColorModel model)
    {
        using var dir = new TempDir();
        var doc = new ImageDocument { ColorModel = model, DpiX = 300, DpiY = 300, HasDpi = true };
        int n = doc.ProcessChannelCount;
        for (int c = 0; c < n; c++)
        {
            var p = new Plane(32, 24, 8);
            // Smooth, distinct levels per channel so lossy coding stays close.
            for (int y = 0; y < 24; y++) for (int x = 0; x < 32; x++) p.Row(y)[x] = (byte)(40 + c * 50 + x * 2);
            doc.Channels.Add(new Channel(ChannelKind.Gray, p));
        }
        var path = dir.File("t.jpg");
        JpegWriter.Write(doc, path, 98);

        var back = ImageReader.Read(path);
        Assert.Equal("JPEG", back.Source.Format);
        Assert.Equal(model, back.ColorModel);
        Assert.Equal(n, back.Channels.Count);
        Assert.Equal(300, back.DpiX, 1);
        for (int c = 0; c < n; c++)
            Assert.InRange(TestImages.Value(back.Channels[c].Plane, 10, 10), 40 + c * 50 + 20 - 6, 40 + c * 50 + 20 + 6);
    }
}
