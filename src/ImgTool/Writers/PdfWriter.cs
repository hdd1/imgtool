using System.Globalization;
using System.IO.Compression;
using System.Text;
using ImgTool.Core;

namespace ImgTool.Writers;

/// <summary>
/// Single-page PDF with the image at its physical size (from DPI), Flate (zip) compressed.
/// Gray/RGB/CMYK with the embedded ICC profile; spot channels are kept as separate inks
/// through a DeviceN color space (CMYK or Gray + spots), like Photoshop PDF does.
/// Expects a flattened 8-bit document (see App.WriteAtomic).
/// </summary>
public static class PdfWriter
{
    private const double MaxPageSize = 14400; // PDF page size limit in points (200 in); larger pages use UserUnit

    public static void Write(ImageDocument doc, string path)
    {
        if (doc.BitDepth != 8) throw new InvalidOperationException("PDF writer expects 8-bit data.");

        var process = doc.Channels.Take(doc.ProcessChannelCount).ToList();
        var spots = doc.ColorModel == ColorModel.Rgb ? [] : doc.Channels.Where(c => c.Kind == ChannelKind.Spot).ToList();
        int dropped = doc.Channels.Count - process.Count - spots.Count;
        if (dropped > 0)
            doc.Warn(doc.ColorModel == ColorModel.Rgb && doc.Channels.Any(c => c.Kind == ChannelKind.Spot)
                ? $"PDF output drops {dropped} extra channel(s): spot colors are kept only for CMYK and Gray images."
                : $"PDF output drops {dropped} mask/extra channel(s).");

        var (dpiX, dpiY) = doc.EffectiveDpi();
        double wPt = doc.Width / dpiX * 72, hPt = doc.Height / dpiY * 72;
        double userUnit = Math.Max(1, Math.Ceiling(Math.Max(wPt, hPt) / MaxPageSize));
        wPt /= userUnit;
        hPt /= userUnit;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        var pdf = new PdfFile(fs);
        pdf.Raw("%PDF-1.6\n%âãÏÓ\n");

        int catalog = pdf.Reserve(), pages = pdf.Reserve(), page = pdf.Reserve(), content = pdf.Reserve(), image = pdf.Reserve();

        string? icc = null;
        if (doc.IccProfile is { } profile && IccMatches(profile, doc.ColorModel))
            icc = $"[/ICCBased {pdf.Stream($"/N {process.Count}", Deflate(profile), compressed: true)} 0 R]";

        // Component layout of the image samples and its color space.
        bool grayAsBlack = doc.ColorModel == ColorModel.Gray && spots.Count > 0;
        string colorSpace, decode = "";
        int n = process.Count + spots.Count;
        if (spots.Count == 0)
        {
            colorSpace = icc ?? doc.ColorModel switch
            {
                ColorModel.Gray => "/DeviceGray",
                ColorModel.Rgb => "/DeviceRGB",
                _ => "/DeviceCMYK"
            };
            if (doc.MinIsWhite) decode = " /Decode [1 0]";
        }
        else
        {
            var names = ProcessNames(doc.ColorModel).Concat(SpotNames(spots)).Select(PdfName);
            var function = TintTransform(grayAsBlack ? 1 : 4, spots.Select(s => s.Color?.ToCmyk() ?? [0, 0, 0, 1]).ToList());
            int fn = pdf.Stream($"/FunctionType 4 /Domain [{string.Join(" ", Enumerable.Repeat("0 1", n))}] /Range [0 1 0 1 0 1 0 1]",
                Encoding.ASCII.GetBytes(function), compressed: false);
            string alternate = doc.ColorModel == ColorModel.Cmyk && icc != null ? icc : "/DeviceCMYK";
            colorSpace = $"[/DeviceN [{string.Join(" ", names)}] {alternate} {fn} 0 R]";
        }

        pdf.Begin(catalog);
        pdf.Raw($"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.End();
        pdf.Begin(pages);
        pdf.Raw($"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.End();
        pdf.Begin(page);
        pdf.Raw($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {Num(wPt)} {Num(hPt)}]"
                + (userUnit > 1 ? $" /UserUnit {Num(userUnit)}" : "")
                + $" /Resources << /XObject << /Im0 {image} 0 R >> >> /Contents {content} 0 R >>");
        pdf.End();
        pdf.Stream(content, "", Encoding.ASCII.GetBytes($"q {Num(wPt)} 0 0 {Num(hPt)} 0 0 cm /Im0 Do Q"), compressed: false);

        // Image samples are streamed straight into the file: PNG "Up" prediction + Flate.
        int length = pdf.Reserve();
        pdf.Begin(image);
        pdf.Raw($"<< /Type /XObject /Subtype /Image /Width {doc.Width} /Height {doc.Height} /BitsPerComponent 8"
                + $" /ColorSpace {colorSpace}{decode} /Filter /FlateDecode"
                + $" /DecodeParms << /Predictor 12 /Colors {n} /BitsPerComponent 8 /Columns {doc.Width} >>"
                + $" /Length {length} 0 R >>\nstream\n");
        long start = pdf.Position;
        WriteSamples(doc, process, spots, grayAsBlack, fs);
        long size = pdf.Position - start;
        pdf.Raw("\nendstream");
        pdf.End();
        pdf.Begin(length);
        pdf.Raw(size.ToString(CultureInfo.InvariantCulture));
        pdf.End();

        int info = pdf.Reserve();
        pdf.Begin(info);
        pdf.Raw($"<< /Producer (imgtool) /CreationDate (D:{DateTime.Now:yyyyMMddHHmmss}) >>");
        pdf.End();
        pdf.Finish(catalog, info);
    }

    private static void WriteSamples(ImageDocument doc, List<Channel> process, List<Channel> spots, bool grayAsBlack, Stream output)
    {
        var channels = process.Concat(spots).ToList();
        int n = channels.Count, stride = doc.Width * n;
        var row = new byte[stride + 1];
        var prev = new byte[stride + 1];
        var filtered = new byte[stride + 1];
        using var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true);
        for (int y = 0; y < doc.Height; y++)
        {
            for (int c = 0; c < n; c++)
            {
                var src = channels[c].Plane.Row(y);
                // DeviceN tints are ink amounts (1 = full ink). Photoshop stores spots inverted (255 = no ink),
                // and gray mapped to Black ink is inverted unless the source is MinIsWhite.
                bool invert = channels[c].Kind == ChannelKind.Spot || (grayAsBlack && !doc.MinIsWhite);
                for (int x = 0, di = 1 + c; x < doc.Width; x++, di += n) row[di] = invert ? (byte)(255 - src[x]) : src[x];
            }
            filtered[0] = 2; // PNG "Up"
            for (int i = 1; i <= stride; i++) filtered[i] = (byte)(row[i] - prev[i]);
            z.Write(filtered);
            (row, prev) = (prev, row);
        }
    }

    /// <summary>
    /// PostScript calculator function mapping (process..., spot tints...) to CMYK by multiplying
    /// "paper left uncovered" per ink: out = 1 - (1 - process) * Π(1 - tint * spotCmyk).
    /// </summary>
    public static string TintTransform(int processCount, List<double[]> spotCmyk)
    {
        int n = processCount + spotCmyk.Count;
        var sb = new StringBuilder("{ ");
        for (int j = 0; j < 4; j++)
        {
            // Stack: inputs (n), outputs so far (j), working value (1). Input k is at index (n-1-k) + j + 1.
            int? processInput = processCount == 4 ? j : (j == 3 ? 0 : null);
            if (processInput is { } p) sb.Append(CultureInfo.InvariantCulture, $"{n - 1 - p + j} index 1 exch sub ");
            else sb.Append("1 ");
            for (int i = 0; i < spotCmyk.Count; i++)
            {
                double v = spotCmyk[i][j];
                if (v <= 0) continue;
                sb.Append(CultureInfo.InvariantCulture, $"{n - 1 - (processCount + i) + j + 1} index {Num(v)} mul 1 exch sub mul ");
            }
            sb.Append("1 exch sub ");
        }
        sb.Append(CultureInfo.InvariantCulture, $"{n + 4} 4 roll ");
        for (int i = 0; i < n; i++) sb.Append("pop ");
        return sb.Append('}').ToString();
    }

    private static IEnumerable<string> ProcessNames(ColorModel model) => model == ColorModel.Cmyk
        ? ["Cyan", "Magenta", "Yellow", "Black"]
        : ["Black"];

    /// <summary>DeviceN colorant names must be unique and must not clash with process or reserved names.</summary>
    private static List<string> SpotNames(List<Channel> spots)
    {
        var used = new HashSet<string>(["Cyan", "Magenta", "Yellow", "Black", "All", "None"], StringComparer.Ordinal);
        var result = new List<string>();
        for (int i = 0; i < spots.Count; i++)
        {
            string name = string.IsNullOrWhiteSpace(spots[i].Name) ? $"Spot {i + 1}" : spots[i].Name!;
            string unique = name;
            for (int k = 2; !used.Add(unique); k++) unique = $"{name} {k}";
            result.Add(unique);
        }
        return result;
    }

    /// <summary>PDF name object: UTF-8 bytes, irregular characters written as #xx.</summary>
    public static string PdfName(string name)
    {
        var sb = new StringBuilder("/");
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            bool regular = b is > 0x20 and < 0x7F && "()<>[]{}/%#".IndexOf((char)b) < 0;
            if (regular) sb.Append((char)b);
            else sb.Append(CultureInfo.InvariantCulture, $"#{b:X2}");
        }
        return sb.ToString();
    }

    private static bool IccMatches(byte[] icc, ColorModel model) => (IccInfo.ColorSpace(icc), model) switch
    {
        ("CMYK", ColorModel.Cmyk) or ("RGB", ColorModel.Rgb) or ("GRAY", ColorModel.Gray) => true,
        _ => false
    };

    private static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }

    private static string Num(double v) => Math.Round(v, 4).ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>Minimal PDF object writer: tracks object offsets and writes the xref table.</summary>
    private sealed class PdfFile(Stream s)
    {
        private readonly List<long> _offsets = [];

        public long Position => s.Position;

        public int Reserve()
        {
            _offsets.Add(-1);
            return _offsets.Count;
        }

        public void Begin(int id)
        {
            _offsets[id - 1] = s.Position;
            Raw($"{id} 0 obj\n");
        }

        public void End() => Raw("\nendobj\n");

        public void Raw(string text) => s.Write(Encoding.Latin1.GetBytes(text));

        public int Stream(string dict, byte[] data, bool compressed)
        {
            int id = Reserve();
            Stream(id, dict, data, compressed);
            return id;
        }

        public void Stream(int id, string dict, byte[] data, bool compressed)
        {
            Begin(id);
            Raw($"<< {dict}{(compressed ? " /Filter /FlateDecode" : "")} /Length {data.Length} >>\nstream\n".Replace("<<  ", "<< "));
            s.Write(data);
            Raw("\nendstream");
            End();
        }

        public void Finish(int root, int info)
        {
            long xref = s.Position;
            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {_offsets.Count + 1}\n0000000000 65535 f \n");
            foreach (var o in _offsets) sb.Append(CultureInfo.InvariantCulture, $"{o:D10} 00000 n \n");
            sb.Append(CultureInfo.InvariantCulture,
                $"trailer\n<< /Size {_offsets.Count + 1} /Root {root} 0 R /Info {info} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            Raw(sb.ToString());
        }
    }
}
