using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ImgTool.Core;

namespace ImgTool.Tiff;

/// <summary>Keeps XMP in sync with the processed pixels (dimensions, resolution, bit depth).</summary>
public static class XmpPatcher
{
    public static byte[] Patch(byte[] xmp, ImageDocument doc)
    {
        var s = Encoding.UTF8.GetString(xmp);
        var inv = CultureInfo.InvariantCulture;

        s = SetValue(s, "tiff:ImageWidth", doc.Width.ToString(inv));
        s = SetValue(s, "tiff:ImageLength", doc.Height.ToString(inv));
        s = SetValue(s, "exif:PixelXDimension", doc.Width.ToString(inv));
        s = SetValue(s, "exif:PixelYDimension", doc.Height.ToString(inv));
        if (doc.HasDpi)
        {
            s = SetValue(s, "tiff:XResolution", Rational(doc.DpiX));
            s = SetValue(s, "tiff:YResolution", Rational(doc.DpiY));
            s = SetValue(s, "tiff:ResolutionUnit", "2"); // inches
        }
        s = Regex.Replace(s, @"(<tiff:BitsPerSample>.*?</tiff:BitsPerSample>)",
            m => Regex.Replace(m.Value, @"(<rdf:li>)\d+(</rdf:li>)", $"${{1}}{doc.BitDepth}${{2}}"),
            RegexOptions.Singleline);
        // Embedded XMP thumbnails are stale after processing.
        s = Regex.Replace(s, @"<xmp:Thumbnails>.*?</xmp:Thumbnails>\s*", "", RegexOptions.Singleline);

        return Encoding.UTF8.GetBytes(s);

        static string Rational(double v) => $"{Math.Round(v * 10000).ToString(CultureInfo.InvariantCulture)}/10000";
    }

    private static string SetValue(string xmp, string name, string value)
    {
        var n = Regex.Escape(name);
        xmp = Regex.Replace(xmp, $"({n}\\s*=\\s*\")[^\"]*(\")", $"${{1}}{value}${{2}}");
        return Regex.Replace(xmp, $"(<{n}>)[^<]*(</{n}>)", $"${{1}}{value}${{2}}");
    }
}
