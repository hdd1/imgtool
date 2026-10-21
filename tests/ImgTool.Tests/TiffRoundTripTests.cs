using BitMiracle.LibTiff.Classic;
using ImgTool.Core;
using ImgTool.Tiff;

namespace ImgTool.Tests;

public class TiffRoundTripTests
{
    public static TheoryData<int, bool, Compression, bool, bool> Layouts => new()
    {
        { 8, false, Compression.LZW, false, false },
        { 16, false, Compression.LZW, false, false },
        { 8, true, Compression.ADOBE_DEFLATE, false, false },
        { 16, true, Compression.NONE, true, false },
        { 16, false, Compression.PACKBITS, true, false },
        { 8, false, Compression.LZW, false, true },
        { 16, true, Compression.ADOBE_DEFLATE, true, true },
        { 16, false, Compression.LZW, true, true },
        { 16, false, Compression.ADOBE_DEFLATE, false, true },
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Reads_cmyk_with_spot_channels(int bps, bool separate, Compression comp, bool bigEndian, bool tiled)
    {
        using var dir = new TempDir();
        var spec = new TiffSpec { Bps = bps, Separate = separate, Compression = comp, BigEndian = bigEndian, Tiled = tiled };
        var doc = TiffReader.Read(TestImages.Create(dir.Path, spec));

        Assert.Equal(ColorModel.Cmyk, doc.ColorModel);
        Assert.Equal(6, doc.Channels.Count);
        Assert.Equal(bps, doc.BitDepth);
        Assert.Equal((37, 23), (doc.Width, doc.Height));
        Assert.Equal(300, doc.DpiX, 3);
        Assert.Equal([ChannelKind.Cyan, ChannelKind.Magenta, ChannelKind.Yellow, ChannelKind.Black, ChannelKind.Spot, ChannelKind.Spot],
            doc.Channels.Select(c => c.Kind));
        Assert.Equal(TestImages.SpotNames, doc.Channels.Skip(4).Select(c => c.Name));
        Assert.Equal(50, doc.Channels[5].Color!.Opacity);
        Assert.Equal("CMYK 0/100/0/0", doc.Channels[5].Color!.Describe());
        AssertPattern(doc);
    }

    [Theory]
    [InlineData(8, TiffCompression.Lzw)]
    [InlineData(16, TiffCompression.Zip)]
    [InlineData(16, TiffCompression.None)]
    public void Write_then_read_preserves_pixels_and_metadata(int bps, TiffCompression compression)
    {
        using var dir = new TempDir();
        var doc = TiffReader.Read(TestImages.Create(dir.Path, new TiffSpec { Bps = bps }));
        var outPath = dir.File("out.tif");
        TiffWriter.Write(doc, outPath, compression);

        var back = TiffReader.Read(outPath);
        Assert.Equal(6, back.Channels.Count);
        Assert.Equal(TestImages.SpotNames, back.Channels.Skip(4).Select(c => c.Name));
        Assert.All(back.Channels.Skip(4), c => Assert.Equal(ChannelKind.Spot, c.Kind));
        Assert.Equal(TestImages.FakeIcc, back.IccProfile);
        Assert.Equal(300, back.DpiX, 3);
        AssertPattern(back);

        var ids = back.PhotoshopResources.Select(r => r.Id).ToList();
        Assert.DoesNotContain(PhotoshopResources.Thumbnail, ids);
        Assert.Contains(PhotoshopResources.GridAndGuides, ids); // geometry unchanged
        Assert.Contains((ushort)2000, ids);
        Assert.Equal([9, 8, 7], back.PhotoshopResources.Single(r => r.Id == 0x0421).Data);
    }

    [Fact]
    public void Reads_rgb_and_gray()
    {
        using var dir = new TempDir();
        var rgb = TiffReader.Read(TestImages.Create(dir.Path,
            new TiffSpec { Photometric = Photometric.RGB, SpotCount = 1 }, "rgb.tif"));
        Assert.Equal(ColorModel.Rgb, rgb.ColorModel);
        Assert.Equal(ChannelKind.Spot, rgb.Channels[3].Kind);
        AssertPattern(rgb);

        var gray = TiffReader.Read(TestImages.Create(dir.Path,
            new TiffSpec { Photometric = Photometric.MINISWHITE, SpotCount = 0, Bps = 16 }, "gray.tif"));
        Assert.Equal(ColorModel.Gray, gray.ColorModel);
        Assert.True(gray.MinIsWhite);
        AssertPattern(gray);

        TiffWriter.Write(gray, dir.File("gray-out.tif"), TiffCompression.Lzw);
        Assert.True(TiffReader.Read(dir.File("gray-out.tif")).MinIsWhite);
    }

    [Fact]
    public void Extra_channels_without_photoshop_resources_are_generic()
    {
        using var dir = new TempDir();
        var doc = TiffReader.Read(TestImages.Create(dir.Path, new TiffSpec { PhotoshopResources = false }));
        Assert.Equal(ChannelKind.Extra, doc.Channels[4].Kind);
        Assert.Equal("Extra 1", doc.Channels[4].Name);
    }

    [Fact]
    public void Rejects_non_tiff_input()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("x.tif"), "not a tiff");
        Assert.Throws<UnsupportedImageException>(() => TiffReader.Read(dir.File("x.tif")));
    }

    [Fact]
    public void Xmp_dimensions_are_updated()
    {
        using var dir = new TempDir();
        var doc = TiffReader.Read(TestImages.Create(dir.Path, new TiffSpec()));
        ImageOps.Resize(doc, 20, 10, FilterType.Lanczos3);
        doc.DpiX = doc.DpiY = 150;
        ImageOps.ConvertDepth(doc, 16);
        var xmp = System.Text.Encoding.UTF8.GetString(XmpPatcher.Patch(doc.Xmp!, doc));
        Assert.Contains("tiff:ImageWidth=\"20\"", xmp);
        Assert.Contains("exif:PixelXDimension=\"20\"", xmp);
        Assert.Contains("<tiff:ImageLength>10</tiff:ImageLength>", xmp);
        Assert.Contains("tiff:XResolution=\"1500000/10000\"", xmp);
        Assert.Contains("<rdf:li>16</rdf:li><rdf:li>16</rdf:li>", xmp);
    }

    internal static void AssertPattern(ImageDocument doc)
    {
        for (int s = 0; s < doc.Channels.Count; s++)
        for (int y = 0; y < doc.Height; y++)
        for (int x = 0; x < doc.Width; x++)
            Assert.Equal(TestImages.Pattern(x, y, s, doc.BitDepth), TestImages.Value(doc.Channels[s].Plane, x, y));
    }
}
