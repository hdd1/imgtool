using System.Text.Json;
using BitMiracle.LibJpeg.Classic;
using ImgTool.Tiff;

namespace ImgTool.Tests;

public class CliTests
{
    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = App.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public void Processes_chain_of_operations()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, new TiffSpec { Bps = 16 });
        var output = dir.File("out.tif");
        var log = dir.File("run.log");

        var (code, stdout, _) = Run(input, "-o", output, "--resize", "200%", "--rotate", "90",
            "--extend", "2", "--compress", "zip", "--depth", "8", "--log", log);

        Assert.Equal(0, code);
        Assert.Contains("OK out.tif 50x78 CMYK+2 spot 8-bit", stdout);
        var doc = TiffReader.Read(output);
        Assert.Equal((50, 78, 8), (doc.Width, doc.Height, doc.BitDepth));
        Assert.Equal(TestImages.SpotNames, doc.Channels.Skip(4).Select(c => c.Name));
        Assert.Equal("ADOBE_DEFLATE", doc.Source.Compression);
        Assert.Contains("exit=0", File.ReadAllText(log));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public void Output_is_8_bit_by_default()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, new TiffSpec { Bps = 16 });
        Assert.Equal(0, Run(input, "-o", dir.File("8.tif"), "--resize", "50%").Code);
        Assert.Equal(8, TiffReader.Read(dir.File("8.tif")).BitDepth);
        Assert.Equal(0, Run(input, "-o", dir.File("16.tif"), "--depth", "16").Code);
        Assert.Equal(16, TiffReader.Read(dir.File("16.tif")).BitDepth);
    }

    [Fact]
    public void Pixels_per_cm_are_written_as_dpi_with_same_physical_size()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, new TiffSpec { ResolutionInCm = true });
        Assert.Contains("resolutionUnit: cm", Run("info", input).Out);
        Assert.Equal(0, Run(input, "-o", dir.File("out.tif")).Code);

        using (var tif = BitMiracle.LibTiff.Classic.Tiff.Open(dir.File("out.tif"), "r"))
        {
            Assert.Equal(BitMiracle.LibTiff.Classic.ResUnit.INCH,
                (BitMiracle.LibTiff.Classic.ResUnit)tif.GetField(BitMiracle.LibTiff.Classic.TiffTag.RESOLUTIONUNIT)[0].ToInt());
            Assert.Equal(300, tif.GetField(BitMiracle.LibTiff.Classic.TiffTag.XRESOLUTION)[0].ToDouble(), 2);
        }
        var back = TiffReader.Read(dir.File("out.tif"));
        Assert.Equal("inch", back.Source.ResolutionUnit);
        var res = back.PhotoshopResources.Single(r => r.Id == PhotoshopResources.ResolutionInfo).Data;
        Assert.Equal((1, 1), (res[5], res[13])); // Photoshop shows pixels/inch
    }

    [Fact]
    public void Info_reports_json_and_xml()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, new TiffSpec());

        var (code, json, _) = Run("info", input, "--format", "json");
        Assert.Equal(0, code);
        var root = JsonDocument.Parse(json).RootElement;
        Assert.Equal("CMYK", root.GetProperty("colorModel").GetString());
        Assert.Equal(2, root.GetProperty("spotChannels").GetInt32());
        Assert.Equal(300, root.GetProperty("dpiX").GetDouble());
        Assert.Equal("Test Coated FOGRA39", root.GetProperty("iccDescription").GetString());
        Assert.True(root.GetProperty("hasPaths").GetBoolean());
        var spot = root.GetProperty("channelList")[5];
        Assert.Equal("Лак выборочный", spot.GetProperty("name").GetString());
        Assert.Equal(50, spot.GetProperty("solidity").GetInt32());

        var (_, xml, _) = Run("info", input, "--format", "xml");
        var x = System.Xml.Linq.XDocument.Parse(xml);
        Assert.Equal("2", x.Root!.Element("spotChannels")!.Value);
        Assert.Equal("PANTONE 485 C", x.Root.Element("channelList")!.Elements().ElementAt(4).Attribute("name")!.Value);
    }

    [Theory]
    [InlineData("in.tif")]
    [InlineData("in.tif", "-o")]
    [InlineData("in.tif", "-o", "x.tif", "--resize", "abc")]
    [InlineData("in.tif", "-o", "x.tif", "--bogus")]
    [InlineData("in.tif", "-o", "x.tif", "--rotate", "45")]
    public void Bad_arguments_exit_1(params string[] args)
    {
        var (code, _, err) = Run(args);
        Assert.Equal(1, code);
        Assert.StartsWith("ERROR:", err);
    }

    [Fact]
    public void Unsupported_input_exits_2_and_bad_output_extension_exits_1()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("bad.tif"), "nope");
        Assert.Equal(2, Run(dir.File("bad.tif"), "-o", dir.File("o.tif")).Code);
        Assert.Equal(2, Run(dir.File("missing.tif"), "-o", dir.File("o.tif")).Code);

        var input = TestImages.Create(dir.Path, new TiffSpec());
        Assert.Equal(1, Run(input, "-o", dir.File("o.bmp")).Code);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public void Writes_cmyk_jpeg_with_icc()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, new TiffSpec { Bps = 16 });
        var output = dir.File("out.jpg");
        var (code, stdout, _) = Run(input, "-o", output, "--quality", "95");
        Assert.Equal(0, code);
        Assert.Contains("WARNING: JPEG output drops 2 extra channel(s)", stdout);

        using var fs = File.OpenRead(output);
        var d = new jpeg_decompress_struct(new jpeg_error_mgr());
        d.jpeg_stdio_src(fs);
        d.jpeg_save_markers((int)JPEG_MARKER.APP0 + 2, 0xFFFF);
        d.jpeg_save_markers((int)JPEG_MARKER.APP0 + 14, 0xFFFF);
        d.jpeg_read_header(true);
        Assert.Equal(J_COLOR_SPACE.JCS_CMYK, d.Jpeg_color_space);
        Assert.Equal((37, 23), (d.Image_width, d.Image_height));
        Assert.Contains(d.Marker_list, m => m.Marker == (int)JPEG_MARKER.APP0 + 14); // Adobe marker
        var icc = d.Marker_list.Single(m => m.Marker == (int)JPEG_MARKER.APP0 + 2).Data;
        Assert.Equal(TestImages.FakeIcc, icc.Skip(14).ToArray());
    }

    [Fact]
    public void Writes_png_for_rgb_and_refuses_cmyk()
    {
        using var dir = new TempDir();
        var rgb = TestImages.Create(dir.Path,
            new TiffSpec { Photometric = BitMiracle.LibTiff.Classic.Photometric.RGB, SpotCount = 0, Bps = 16 }, "rgb.tif");
        Assert.Equal(0, Run(rgb, "-o", dir.File("out.png"), "--depth", "16").Code);
        var png = File.ReadAllBytes(dir.File("out.png"));
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png.Take(4));
        Assert.Equal(16, png[24]); // IHDR bit depth
        Assert.Equal(2, png[25]);  // truecolor

        Assert.Equal(0, Run(rgb, "-o", dir.File("out8.png")).Code);
        Assert.Equal(8, File.ReadAllBytes(dir.File("out8.png"))[24]); // 8 bit by default

        var cmyk = TestImages.Create(dir.Path, new TiffSpec());
        Assert.Equal(1, Run(cmyk, "-o", dir.File("cmyk.png")).Code);
    }
}
