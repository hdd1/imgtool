using ImgTool.Core;
using ImgTool.Tiff;

namespace ImgTool.Tests;

public class OperationTests
{
    private static ImageDocument Load(TempDir dir, TiffSpec? spec = null) =>
        TiffReader.Read(TestImages.Create(dir.Path, spec ?? new TiffSpec()));

    [Theory]
    [InlineData(FilterType.Lanczos3)]
    [InlineData(FilterType.Mitchell)]
    [InlineData(FilterType.CatmullRom)]
    [InlineData(FilterType.Bilinear)]
    [InlineData(FilterType.Box)]
    [InlineData(FilterType.Nearest)]
    public void Resize_keeps_flat_channels_exact(FilterType filter)
    {
        using var dir = new TempDir();
        var doc = Load(dir, new TiffSpec { Bps = 16, Pixel = (_, _, s) => 1000 * (s + 1) });
        foreach (var (w, h) in new[] { (100, 61), (11, 7) })
        {
            ImageOps.Resize(doc, w, h, filter);
            for (int s = 0; s < doc.Channels.Count; s++)
                Assert.All(doc.Channels[s].Plane.Row16(h / 2).ToArray(), v => Assert.Equal(1000 * (s + 1), v));
        }
    }

    [Fact]
    public void Box_downscale_averages_blocks()
    {
        var p = new Plane(4, 2, 8);
        byte[] data = [0, 100, 200, 50, 100, 200, 0, 50];
        data.CopyTo(p.Data, 0);
        var r = Resampler.Resize(p, 2, 1, FilterType.Box);
        Assert.Equal(100, r.Row(0)[0]); // (0+100+100+200)/4
        Assert.Equal(75, r.Row(0)[1]);  // (200+50+0+50)/4
    }

    [Fact]
    public void Resize_command_fit_fill_exact_and_physical_units()
    {
        using var dir = new TempDir();
        var s = new Settings();

        var doc = Load(dir); // 37x23 @300dpi
        new ResizeOp(Length.Parse("100"), Length.Parse("100")).Apply(doc, s);
        Assert.Equal((100, 62), (doc.Width, doc.Height));

        doc = Load(dir);
        s.Mode = ResizeMode.Fill;
        new ResizeOp(Length.Parse("100"), Length.Parse("100")).Apply(doc, s);
        Assert.Equal((161, 100), (doc.Width, doc.Height));

        doc = Load(dir);
        s.Mode = ResizeMode.Exact;
        new ResizeOp(Length.Parse("50"), Length.Parse("40")).Apply(doc, s);
        Assert.Equal((50, 40), (doc.Width, doc.Height));

        doc = Load(dir);
        var (w, h) = Geometry.ParseSize("200%");
        new ResizeOp(w, h).Apply(doc, s);
        Assert.Equal((74, 46), (doc.Width, doc.Height));

        doc = Load(dir);
        new ResizeOp(Length.Parse("25.4mm"), null).Apply(doc, s);
        Assert.Equal((300, 186), (doc.Width, doc.Height));
        Assert.Contains((ushort)2000, PhotoshopResources.PrepareForWrite(doc).Select(r => r.Id)); // paths survive resize
        Assert.DoesNotContain(PhotoshopResources.GridAndGuides, PhotoshopResources.PrepareForWrite(doc).Select(r => r.Id));
    }

    [Fact]
    public void Resample_dpi_keeps_physical_size_and_updates_resolution_info()
    {
        using var dir = new TempDir();
        var doc = Load(dir);
        new DpiOp(150, Resample: true).Apply(doc, new Settings());
        Assert.Equal((19, 12), (doc.Width, doc.Height));
        Assert.Equal(150, doc.DpiX);

        var outPath = dir.File("out.tif");
        TiffWriter.Write(doc, outPath, TiffCompression.Lzw);
        var back = TiffReader.Read(outPath);
        Assert.Equal(150, back.DpiX, 3);
        Assert.Equal((150.0, 150.0), PhotoshopResources.ReadResolution(back.PhotoshopResources));
        Assert.Equal(6, back.Channels.Count);
        Assert.Equal(TestImages.SpotNames, back.Channels.Skip(4).Select(c => c.Name));
    }

    [Fact]
    public void Dpi_without_resample_only_changes_label()
    {
        using var dir = new TempDir();
        var doc = Load(dir);
        new DpiOp(72, Resample: false).Apply(doc, new Settings());
        Assert.Equal((37, 23), (doc.Width, doc.Height));
        Assert.Equal(72, doc.DpiX);
        TiffRoundTripTests.AssertPattern(doc);
    }

    [Fact]
    public void Crop_takes_rectangle_and_drops_paths()
    {
        using var dir = new TempDir();
        var doc = Load(dir);
        var (w, h, x, y) = Geometry.ParseRect("10x5+3+4");
        new CropOp(w, h, x, y).Apply(doc, new Settings());
        Assert.Equal((10, 5), (doc.Width, doc.Height));
        for (int s = 0; s < 6; s++)
            Assert.Equal(TestImages.Pattern(3 + 2, 4 + 1, s, 8), TestImages.Value(doc.Channels[s].Plane, 2, 1));
        Assert.DoesNotContain(PhotoshopResources.PrepareForWrite(doc), r => PhotoshopResources.IsPath(r.Id));
        Assert.Contains(doc.Warnings, w => w.Contains("paths"));
    }

    [Fact]
    public void Crop_is_clipped_to_image()
    {
        using var dir = new TempDir();
        var doc = Load(dir);
        new CropOp(Length.Parse("100"), Length.Parse("100"), Length.Parse("30"), Length.Parse("20")).Apply(doc, new Settings());
        Assert.Equal((7, 3), (doc.Width, doc.Height));
        Assert.Throws<UsageException>(() =>
            new CropOp(Length.Parse("5"), Length.Parse("5"), Length.Parse("50"), Length.Parse("0")).Apply(doc, new Settings()));
    }

    [Fact]
    public void Extend_fills_with_paper_by_default_and_custom_values()
    {
        using var dir = new TempDir();
        var doc = Load(dir);
        var (t, r, b, l) = Geometry.ParseMargins("1,2,3,4");
        new ExtendOp(t, r, b, l).Apply(doc, new Settings());
        Assert.Equal((37 + 6, 23 + 4), (doc.Width, doc.Height));
        // Paper = no ink: 0 for CMYK process channels, max for Photoshop spot channels (stored inverted).
        Assert.All(doc.Channels.Take(4), c => Assert.Equal(0, TestImages.Value(c.Plane, 0, 0)));
        Assert.All(doc.Channels.Skip(4), c => Assert.Equal(255, TestImages.Value(c.Plane, 0, 0)));
        Assert.Equal(TestImages.Pattern(0, 0, 4, 8), TestImages.Value(doc.Channels[4].Plane, 4, 1));

        var rgb = TiffReader.Read(TestImages.Create(dir.Path, new TiffSpec { Photometric = BitMiracle.LibTiff.Classic.Photometric.RGB, SpotCount = 0 }, "rgb.tif"));
        new ExtendOp(Length.Parse("1"), Length.Parse("1"), Length.Parse("1"), Length.Parse("1")).Apply(rgb, new Settings());
        Assert.All(rgb.Channels, c => Assert.Equal(255, TestImages.Value(c.Plane, 0, 0))); // RGB paper = white

        var doc2 = Load(dir);
        new ExtendOp(Length.Parse("1"), Length.Parse("0"), Length.Parse("0"), Length.Parse("0"))
            .Apply(doc2, new Settings { ExtendFill = [100] });
        Assert.All(doc2.Channels, c => Assert.Equal(255, TestImages.Value(c.Plane, 5, 0)));
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void Rotate_maps_pixels(int degrees)
    {
        using var dir = new TempDir();
        var doc = Load(dir, new TiffSpec { Bps = 16 });
        new RotateOp(degrees).Apply(doc, new Settings());
        int w = 37, h = 23;
        Assert.Equal(degrees == 180 ? (w, h) : (h, w), (doc.Width, doc.Height));
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var (nx, ny) = degrees switch
            {
                90 => (h - 1 - y, x),
                180 => (w - 1 - x, h - 1 - y),
                _ => (y, w - 1 - x)
            };
            Assert.Equal(TestImages.Pattern(x, y, 5, 16), TestImages.Value(doc.Channels[5].Plane, nx, ny));
        }
    }

    [Fact]
    public void Flip_mirrors()
    {
        using var dir = new TempDir();
        var doc = Load(dir);
        new FlipOp(Horizontal: true).Apply(doc, new Settings());
        Assert.Equal(TestImages.Pattern(36, 2, 1, 8), TestImages.Value(doc.Channels[1].Plane, 0, 2));
        new FlipOp(Horizontal: false).Apply(doc, new Settings());
        Assert.Equal(TestImages.Pattern(36, 22, 1, 8), TestImages.Value(doc.Channels[1].Plane, 0, 0));
    }

    [Fact]
    public void Depth_conversion_round_trips()
    {
        using var dir = new TempDir();
        var doc = Load(dir);
        ImageOps.ConvertDepth(doc, 16);
        Assert.Equal(16, doc.BitDepth);
        Assert.Equal(TestImages.Pattern(3, 3, 0, 8) * 257, TestImages.Value(doc.Channels[0].Plane, 3, 3));
        ImageOps.ConvertDepth(doc, 8);
        TiffRoundTripTests.AssertPattern(doc);
    }

    [Theory]
    [InlineData("1200x800", 1200.0, 800.0)]
    [InlineData("1200x", 1200.0, null)]
    [InlineData("x800", null, 800.0)]
    [InlineData("1200", 1200.0, null)]
    [InlineData("100pxx50px", 100.0, 50.0)]
    [InlineData("210mmx297mm", 210.0, 297.0)]
    [InlineData("50%", 50.0, 50.0)]
    public void Parses_sizes(string text, double? w, double? h)
    {
        var (pw, ph) = Geometry.ParseSize(text);
        Assert.Equal(w, pw?.Value);
        Assert.Equal(h, ph?.Value);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("10x10x10")]
    [InlineData("-5x10")]
    public void Rejects_bad_sizes(string text) => Assert.Throws<UsageException>(() => Geometry.ParseSize(text));
}
