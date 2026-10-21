using System.Globalization;
using System.Text.RegularExpressions;

namespace ImgTool.Core;

public enum LengthUnit { Px, Percent, Mm, Cm, In, Pt }

/// <summary>A length with unit, e.g. "1200", "1200px", "50%", "210mm", "3.5in".</summary>
public readonly record struct Length(double Value, LengthUnit Unit)
{
    public const string Pattern = @"\d+(?:\.\d+)?(?:px|mm|cm|in|pt|%)?";

    public static Length Parse(string text)
    {
        var m = Regex.Match(text.Trim(), @"^(\d+(?:\.\d+)?)(px|mm|cm|in|pt|%)?$", RegexOptions.IgnoreCase);
        if (!m.Success)
            throw new UsageException($"Invalid length '{text}'. Examples: 1200, 1200px, 50%, 210mm, 3cm, 2in.");
        double value = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var unit = m.Groups[2].Value.ToLowerInvariant() switch
        {
            "" or "px" => LengthUnit.Px,
            "%" => LengthUnit.Percent,
            "mm" => LengthUnit.Mm,
            "cm" => LengthUnit.Cm,
            "in" => LengthUnit.In,
            _ => LengthUnit.Pt
        };
        return new Length(value, unit);
    }

    public bool IsPhysical => Unit is LengthUnit.Mm or LengthUnit.Cm or LengthUnit.In or LengthUnit.Pt;

    /// <summary>Converts to (fractional) pixels. Percent is relative to <paramref name="reference"/> pixels.</summary>
    public double ToPixels(double dpi, int reference) => Unit switch
    {
        LengthUnit.Px => Value,
        LengthUnit.Percent => Value / 100 * reference,
        LengthUnit.Mm => Value / 25.4 * dpi,
        LengthUnit.Cm => Value / 2.54 * dpi,
        LengthUnit.In => Value * dpi,
        _ => Value / 72 * dpi
    };
}

/// <summary>Parsers for ImageMagick-like geometry strings.</summary>
public static class Geometry
{
    /// <summary>"WxH", "W", "xH", "50%" (single percent applies to both sides).</summary>
    public static (Length? W, Length? H) ParseSize(string text)
    {
        var m = Regex.Match(text.Trim(), $"^(?<w>{Length.Pattern})?(?:x(?<h>{Length.Pattern})?)?$", RegexOptions.IgnoreCase);
        if (!m.Success || (!m.Groups["w"].Success && !m.Groups["h"].Success))
            throw new UsageException($"Invalid size '{text}'. Examples: 1200x800, 1200x, x800, 50%, 210mmx297mm.");
        Length? w = m.Groups["w"].Success ? Length.Parse(m.Groups["w"].Value) : null;
        Length? h = m.Groups["h"].Success ? Length.Parse(m.Groups["h"].Value) : null;
        if (w is { Unit: LengthUnit.Percent } && h is null && !text.Contains('x', StringComparison.OrdinalIgnoreCase))
            h = w;
        return (w, h);
    }

    /// <summary>"WxH+X+Y" (offsets optional).</summary>
    public static (Length W, Length H, Length X, Length Y) ParseRect(string text)
    {
        var m = Regex.Match(text.Trim(),
            $"^(?<w>{Length.Pattern})x(?<h>{Length.Pattern})(?:\\+(?<x>{Length.Pattern})\\+(?<y>{Length.Pattern}))?$",
            RegexOptions.IgnoreCase);
        if (!m.Success)
            throw new UsageException($"Invalid rectangle '{text}'. Examples: 1000x800+100+50, 200mmx100mm+5mm+5mm.");
        var zero = new Length(0, LengthUnit.Px);
        return (Length.Parse(m.Groups["w"].Value), Length.Parse(m.Groups["h"].Value),
            m.Groups["x"].Success ? Length.Parse(m.Groups["x"].Value) : zero,
            m.Groups["y"].Success ? Length.Parse(m.Groups["y"].Value) : zero);
    }

    /// <summary>CSS-like margins: "A", "V,H", "T,H,B" or "T,R,B,L".</summary>
    public static (Length Top, Length Right, Length Bottom, Length Left) ParseMargins(string text)
    {
        var p = text.Split(',', StringSplitOptions.TrimEntries).Select(Length.Parse).ToArray();
        return p.Length switch
        {
            1 => (p[0], p[0], p[0], p[0]),
            2 => (p[0], p[1], p[0], p[1]),
            3 => (p[0], p[1], p[2], p[1]),
            4 => (p[0], p[1], p[2], p[3]),
            _ => throw new UsageException($"Invalid margins '{text}'. Use 1 to 4 comma-separated lengths (top,right,bottom,left).")
        };
    }
}
