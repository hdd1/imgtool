using BitMiracle.LibTiff.Classic;
using ImgTool.Core;
using ImgTool.Tiff;

namespace ImgTool.Tests;

/// <summary>Layered Photoshop TIFFs without a background: composite + transparency channel.</summary>
public class TransparencyTests
{
    private static readonly TiffSpec PhotoshopLike = new() { Alpha = ExtraSample.ASSOCALPHA };

    [Fact]
    public void Transparency_listed_in_photoshop_lists_does_not_shift_spot_names()
    {
        using var dir = new TempDir();
        var doc = TiffReader.Read(TestImages.Create(dir.Path, PhotoshopLike));

        Assert.Equal(7, doc.Channels.Count);
        Assert.Equal(ChannelKind.Alpha, doc.Channels[4].Kind);
        Assert.True(doc.Channels[4].AlphaAssociated);
        Assert.Equal(TestImages.TransparencyName, doc.Channels[4].Name);
        Assert.Equal([ChannelKind.Spot, ChannelKind.Spot], doc.Channels.Skip(5).Select(c => c.Kind));
        Assert.Equal(TestImages.SpotNames, doc.Channels.Skip(5).Select(c => c.Name));
        Assert.Equal(50, doc.Channels[6].Color!.Opacity);
    }

    [Fact]
    public void Alpha_not_listed_is_skipped_when_mapping_names()
    {
        // Writers other than Photoshop may list only the non-alpha extra channels.
        using var dir = new TempDir();
        var spec = PhotoshopLike with { PhotoshopResources = false };
        var path = TestImages.Create(dir.Path, spec);
        var doc = TiffReader.Read(path);
        doc.PhotoshopResources = TestImages.BuildResources(new TiffSpec()); // lists the 2 spots only
        doc.Channels[5].PsListIndex = 0;
        doc.Channels[6].PsListIndex = 1;
        TiffWriter.Write(doc, dir.File("relisted.tif"), TiffCompression.Lzw);

        var back = TiffReader.Read(dir.File("relisted.tif"));
        Assert.Equal(ChannelKind.Alpha, back.Channels[4].Kind);
        Assert.Equal(TestImages.SpotNames, back.Channels.Skip(5).Select(c => c.Name));
    }

    [Fact]
    public void Default_keeps_transparency_through_write()
    {
        using var dir = new TempDir();
        var doc = TiffReader.Read(TestImages.Create(dir.Path, PhotoshopLike));
        TiffWriter.Write(doc, dir.File("out.tif"), TiffCompression.Lzw);

        var back = TiffReader.Read(dir.File("out.tif"));
        Assert.Equal(7, back.Channels.Count);
        Assert.Equal(ChannelKind.Alpha, back.Channels[4].Kind);
        Assert.True(back.Channels[4].AlphaAssociated);
        Assert.Equal(TestImages.SpotNames, back.Channels.Skip(5).Select(c => c.Name));
        TiffRoundTripTests.AssertPattern(back);
    }

    [Fact]
    public void Flatten_associated_cmyk_keeps_premultiplied_ink_and_removes_alpha()
    {
        using var dir = new TempDir();
        // C=200 everywhere (premultiplied), alpha = 0 / 51 (20%) / 255 by column, spots = 77.
        var spec = PhotoshopLike with
        {
            Pixel = (x, _, s) => s switch { < 4 => 200, 4 => x % 3 == 0 ? 0 : x % 3 == 1 ? 51 : 255, _ => 77 }
        };
        var doc = TiffReader.Read(TestImages.Create(dir.Path, spec));
        ImageOps.Flatten(doc);

        Assert.Equal(6, doc.Channels.Count);
        Assert.DoesNotContain(doc.Channels, c => c.Kind == ChannelKind.Alpha);
        // Over white (0 ink) premultiplied ink is the final ink.
        Assert.Equal(200, TestImages.Value(doc.Channels[0].Plane, 1, 0));
        Assert.Equal(77, TestImages.Value(doc.Channels[5].Plane, 1, 0)); // spots untouched

        TiffWriter.Write(doc, dir.File("flat.tif"), TiffCompression.Lzw);
        var back = TiffReader.Read(dir.File("flat.tif"));
        Assert.Equal(6, back.Channels.Count);
        Assert.Equal(TestImages.SpotNames, back.Channels.Skip(4).Select(c => c.Name));
        Assert.All(back.Channels.Skip(4), c => Assert.Equal(ChannelKind.Spot, c.Kind));
        Assert.Equal(TestImages.SpotNames, PhotoshopResources.ReadChannelNames(back.PhotoshopResources));
        Assert.Equal(2, PhotoshopResources.ReadDisplayInfo(back.PhotoshopResources).Count);
        Assert.Equal(8, back.PhotoshopResources.Single(r => r.Id == PhotoshopResources.ChannelIds).Data.Length);
    }

    [Fact]
    public void Flatten_unassociated_rgb_blends_with_white()
    {
        using var dir = new TempDir();
        var spec = new TiffSpec
        {
            Photometric = Photometric.RGB, SpotCount = 0, Alpha = ExtraSample.UNASSALPHA,
            Pixel = (x, _, s) => s < 3 ? 100 : x % 2 == 0 ? 0 : 51
        };
        var doc = TiffReader.Read(TestImages.Create(dir.Path, spec));
        ImageOps.Flatten(doc);

        Assert.Equal(3, doc.Channels.Count);
        Assert.Equal(255, TestImages.Value(doc.Channels[0].Plane, 0, 0));        // fully transparent -> white
        Assert.Equal(224, TestImages.Value(doc.Channels[0].Plane, 1, 0));        // 100*0.2 + 255*0.8
    }

    [Fact]
    public void Flatten_without_alpha_is_noop()
    {
        using var dir = new TempDir();
        var doc = TiffReader.Read(TestImages.Create(dir.Path, new TiffSpec()));
        Assert.False(ImageOps.Flatten(doc));
        TiffRoundTripTests.AssertPattern(doc);
    }

    [Fact]
    public void Extend_keeps_new_margins_transparent()
    {
        using var dir = new TempDir();
        var doc = TiffReader.Read(TestImages.Create(dir.Path, PhotoshopLike));
        new ExtendOp(Length.Parse("2"), Length.Parse("2"), Length.Parse("2"), Length.Parse("2")).Apply(doc, new Settings());
        Assert.Equal(0, TestImages.Value(doc.Channels[4].Plane, 0, 0));   // alpha: transparent
        Assert.Equal(0, TestImages.Value(doc.Channels[0].Plane, 0, 0));   // premultiplied color
        Assert.Equal(255, TestImages.Value(doc.Channels[5].Plane, 0, 0)); // spot: no ink
    }

    [Fact]
    public void Cli_flatten_and_layer_resources()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, PhotoshopLike);
        var o = new StringWriter();
        Assert.Equal(0, App.Run([input, "-o", dir.File("flat.tif"), "--flatten", "--resize", "50%"], o, new StringWriter()));
        Assert.Contains("CMYK+2 spot", o.ToString());
        Assert.DoesNotContain("extra", o.ToString());
        Assert.Null(TiffReader.Read(dir.File("flat.tif")).Alpha);

        // JPEG has no transparency: flattened automatically, no "dropped channel" warning for alpha.
        o = new StringWriter();
        Assert.Equal(0, App.Run([input, "-o", dir.File("out.jpg")], o, new StringWriter()));
        Assert.Contains("drops 2 extra", o.ToString());
    }
}
