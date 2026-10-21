using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using BitMiracle.LibTiff.Classic;
using ImgTool.Tiff;
using ImgTool.Writers;

namespace ImgTool.Tests;

public class PdfTests
{
    private static (int Code, string Out) Run(params string[] args)
    {
        var o = new StringWriter();
        int code = App.Run(args, o, new StringWriter());
        return (code, o.ToString());
    }

    [Fact]
    public void Cmyk_with_spots_and_alpha_becomes_flat_devicen_image()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, new TiffSpec { Alpha = ExtraSample.ASSOCALPHA, Bps = 16 });
        var (code, stdout) = Run(input, "-o", dir.File("out.pdf"));
        Assert.Equal(0, code);
        Assert.DoesNotContain("WARNING", stdout);

        var pdf = Pdf.Load(dir.File("out.pdf"));
        Assert.Contains("/DeviceN [/Cyan /Magenta /Yellow /Black /PANTONE#20485#20C /#D0#9B#D0#B0#D0#BA#20", pdf.Text);
        Assert.Contains("[/ICCBased", pdf.Text);
        Assert.Contains("/MediaBox [0 0 8.88 5.52]", pdf.Text); // 37x23 px at 300 dpi

        // Samples: C M Y K, then spot tints = inverted Photoshop spot values. Alpha is gone (flattened).
        var src = TiffReader.Read(input);
        Assert.Equal(6 * 37 * 23, pdf.Samples.Length);
        int x = 5, y = 7;
        int Src(int ch) => (TestImages.Value(src.Channels[ch].Plane, x, y) + 128) / 257;
        int Out(int c) => pdf.Samples[(y * 37 + x) * 6 + c];
        Assert.Equal(Src(5), 255 - Out(4));
        Assert.Equal(Src(6), 255 - Out(5));
        Assert.True(pdf.XrefValid);
    }

    [Fact]
    public void Gray_with_spot_maps_gray_to_black_ink()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, new TiffSpec { Photometric = Photometric.MINISBLACK, SpotCount = 1 });
        Assert.Equal(0, Run(input, "-o", dir.File("out.pdf")).Code);
        var pdf = Pdf.Load(dir.File("out.pdf"));
        Assert.Contains("/DeviceN [/Black /PANTONE#20485#20C] /DeviceCMYK", pdf.Text);
        var src = TiffReader.Read(input);
        Assert.Equal(255 - TestImages.Value(src.Channels[0].Plane, 3, 4), pdf.Samples[(4 * 37 + 3) * 2]);
    }

    [Fact]
    public void Rgb_drops_spots_with_warning()
    {
        using var dir = new TempDir();
        var input = TestImages.Create(dir.Path, new TiffSpec { Photometric = Photometric.RGB, SpotCount = 1 });
        var (code, stdout) = Run(input, "-o", dir.File("out.pdf"));
        Assert.Equal(0, code);
        Assert.Contains("PDF output drops 1", stdout);
        var pdf = Pdf.Load(dir.File("out.pdf"));
        Assert.Contains("/ColorSpace /DeviceRGB", pdf.Text); // the fixture ICC is CMYK, so it is not used
        Assert.Equal(3 * 37 * 23, pdf.Samples.Length);
    }

    [Theory]
    // CMYK input, spot = Lab red-ish (PANTONE 485-like) and CMYK 0/100/0/0.
    [InlineData(new[] { 0.0, 0, 0, 0, 0, 0 }, new[] { 0.0, 0, 0, 0 })]
    [InlineData(new[] { 0.2, 0.3, 0.4, 0.5, 0, 0 }, new[] { 0.2, 0.3, 0.4, 0.5 })]
    [InlineData(new[] { 0.0, 0, 0, 0, 0, 1 }, new[] { 0.0, 1, 0, 0 })]
    [InlineData(new[] { 0.5, 0, 0, 0, 0, 0.5 }, new[] { 0.5, 0.5, 0, 0 })]
    [InlineData(new[] { 0.0, 0.5, 0, 0, 0, 0.5 }, new[] { 0.0, 0.75, 0, 0 })]
    public void Tint_transform_mixes_inks(double[] input, double[] expected)
    {
        var spots = new List<double[]> { new[] { 0.0, 0.9, 0.95, 0.0 }, new[] { 0.0, 1.0, 0.0, 0.0 } };
        var fn = PdfWriter.TintTransform(4, spots);
        var result = PostScript.Run(fn, input);
        Assert.Equal(4, result.Length);
        for (int i = 0; i < 4; i++) Assert.Equal(expected[i], result[i], 6);
    }

    [Fact]
    public void Tint_transform_gray_as_black()
    {
        var fn = PdfWriter.TintTransform(1, [[0.0, 0.0, 0.0, 0.4]]);
        // K = 1 - (1 - 0.5) * (1 - 0.5 * 0.4)
        Assert.Equal([0, 0, 0, 0.6],PostScript.Run(fn, [0.5, 0.5]).Select(v => Math.Round(v, 6)));
    }

    [Fact]
    public void Names_escape_non_ascii_and_delimiters() =>
        Assert.Equal("/Silver#20#28new#29#23", PdfWriter.PdfName("Silver (new)#"));

    /// <summary>Just enough PDF parsing for imgtool's own single-image output.</summary>
    private sealed record Pdf(string Text, byte[] Samples, bool XrefValid)
    {
        public static Pdf Load(string path)
        {
            var bytes = File.ReadAllBytes(path);
            var text = Encoding.Latin1.GetString(bytes);
            Assert.StartsWith("%PDF-", text);

            var m = Regex.Match(text, @"/Subtype /Image /Width (\d+) .*?/Colors (\d+) .*?/Length (\d+) 0 R >>\nstream\n");
            Assert.True(m.Success);
            int width = int.Parse(m.Groups[1].Value), n = int.Parse(m.Groups[2].Value);
            var lenMatch = Regex.Match(text, $@"\n{m.Groups[3].Value} 0 obj\n(\d+)");
            int start = m.Index + m.Length, length = int.Parse(lenMatch.Groups[1].Value);

            using var z = new ZLibStream(new MemoryStream(bytes, start, length), CompressionMode.Decompress);
            using var raw = new MemoryStream();
            z.CopyTo(raw);
            // Undo PNG "Up" prediction (each row: filter byte + samples).
            var data = raw.ToArray();
            int stride = width * n;
            var samples = new List<byte>();
            var prev = new byte[stride];
            for (int r = 0; r * (stride + 1) < data.Length; r++)
            {
                Assert.Equal(2, data[r * (stride + 1)]);
                for (int i = 0; i < stride; i++) prev[i] = (byte)(prev[i] + data[r * (stride + 1) + 1 + i]);
                samples.AddRange(prev);
            }

            // Every xref entry must point at "<id> 0 obj".
            int xref = int.Parse(Regex.Match(text, @"startxref\n(\d+)").Groups[1].Value);
            var entries = Regex.Matches(text[xref..], @"(\d{10}) 00000 n ");
            bool valid = entries.Count > 0 && entries.Select((e, i) =>
                text[int.Parse(e.Groups[1].Value)..].StartsWith($"{i + 1} 0 obj")).All(v => v);
            return new Pdf(text, samples.ToArray(), valid);
        }
    }

    /// <summary>Tiny interpreter for the operators imgtool's tint transform uses.</summary>
    private static class PostScript
    {
        public static double[] Run(string program, double[] input)
        {
            var stack = new List<double>(input);
            foreach (var tok in program.Trim('{', '}', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                double Pop() { var v = stack[^1]; stack.RemoveAt(stack.Count - 1); return v; }
                switch (tok)
                {
                    case "index": { int i = (int)Pop(); stack.Add(stack[stack.Count - 1 - i]); break; }
                    case "exch": { var b = Pop(); var a = Pop(); stack.Add(b); stack.Add(a); break; }
                    case "sub": { var b = Pop(); var a = Pop(); stack.Add(a - b); break; }
                    case "mul": stack.Add(Pop() * Pop()); break;
                    case "pop": Pop(); break;
                    case "roll":
                    {
                        int j = (int)Pop(), n = (int)Pop();
                        var top = stack.GetRange(stack.Count - n, n);
                        stack.RemoveRange(stack.Count - n, n);
                        for (int k = 0; k < n; k++) stack.Add(top[((k - j) % n + n) % n]);
                        break;
                    }
                    default: stack.Add(double.Parse(tok, CultureInfo.InvariantCulture)); break;
                }
            }
            return stack.ToArray();
        }
    }
}
