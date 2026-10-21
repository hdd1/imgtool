namespace ImgTool.Core;

public enum ColorModel { Gray, Rgb, Cmyk }

/// <summary>
/// Alpha = TIFF transparency (ExtraSamples 1/2); Spot = Photoshop spot color channel;
/// Mask = Photoshop alpha channel (saved selection); Extra = unidentified extra channel.
/// </summary>
public enum ChannelKind { Gray, Red, Green, Blue, Cyan, Magenta, Yellow, Black, Alpha, Spot, Mask, Extra }

/// <summary>
/// Spot/alpha channel display properties as stored by Photoshop (DisplayInfo resource).
/// ColorSpace: 0=RGB, 1=HSB, 2=CMYK, 7=Lab, 8=Gray.
/// </summary>
public sealed record ChannelColor(ushort ColorSpace, ushort[] Components, int Opacity)
{
    public string ColorSpaceName => ColorSpace switch
    {
        0 => "RGB", 1 => "HSB", 2 => "CMYK", 7 => "Lab", 8 => "Gray", _ => $"#{ColorSpace}"
    };

    /// <summary>Human readable color, e.g. "CMYK 0/100/100/0" or "Lab 54/81/70".</summary>
    public string Describe()
    {
        var c = Components;
        return ColorSpace switch
        {
            0 => $"RGB {c[0] / 257}/{c[1] / 257}/{c[2] / 257}",
            // Photoshop stores CMYK color components inverted: 0 = 100% ink.
            2 => $"CMYK {Pct(65535 - c[0])}/{Pct(65535 - c[1])}/{Pct(65535 - c[2])}/{Pct(65535 - c[3])}",
            7 => $"Lab {c[0] / 100.0:0.#}/{(short)c[1] / 100.0:0.#}/{(short)c[2] / 100.0:0.#}",
            1 => $"HSB {Math.Round(c[0] / 65535.0 * 360)}°/{Pct(c[1])}%/{Pct(c[2])}%",
            8 => $"Gray {c[0] / 100.0:0.#}%",
            _ => $"{ColorSpaceName} {c[0]}/{c[1]}/{c[2]}/{c[3]}"
        };

        static string Pct(int v) => Math.Round(v / 655.35).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Approximate CMYK (0..1) of the color, without color management. Good enough for the alternate
    /// (on-screen/composite) appearance of a spot color; separations keep the spot itself.
    /// </summary>
    public double[] ToCmyk()
    {
        var c = Components;
        switch (ColorSpace)
        {
            case 2:
                return [(65535 - c[0]) / 65535.0, (65535 - c[1]) / 65535.0, (65535 - c[2]) / 65535.0, (65535 - c[3]) / 65535.0];
            case 8:
                return [0, 0, 0, Math.Clamp(c[0] / 10000.0, 0, 1)];
            case 0:
                return RgbToCmyk(c[0] / 65535.0, c[1] / 65535.0, c[2] / 65535.0);
            case 1:
            {
                double h = c[0] / 65535.0 * 6, s = c[1] / 65535.0, v = c[2] / 65535.0;
                int i = (int)Math.Floor(h) % 6;
                double f = h - Math.Floor(h), p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
                var (r, g, b) = i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
                return RgbToCmyk(r, g, b);
            }
            case 7:
            {
                // Lab (D50) -> XYZ -> linear sRGB (Bradford-adapted matrix) -> sRGB.
                double L = c[0] / 100.0, a = (short)c[1] / 100.0, bb = (short)c[2] / 100.0;
                double fy = (L + 16) / 116, fx = fy + a / 500, fz = fy - bb / 200;
                static double F(double t) => t > 6.0 / 29 ? t * t * t : 3 * (6.0 / 29) * (6.0 / 29) * (t - 4.0 / 29);
                double x = 0.9642 * F(fx), y = F(fy), z = 0.8249 * F(fz);
                double rl = 3.1339 * x - 1.6169 * y - 0.4906 * z;
                double gl = -0.9788 * x + 1.9161 * y + 0.0335 * z;
                double bl = 0.0719 * x - 0.2290 * y + 1.4052 * z;
                static double G(double u) => Math.Clamp(u <= 0.0031308 ? 12.92 * u : 1.055 * Math.Pow(u, 1 / 2.4) - 0.055, 0, 1);
                return RgbToCmyk(G(rl), G(gl), G(bl));
            }
            default:
                return [0, 0, 0, 1];
        }

        static double[] RgbToCmyk(double r, double g, double b)
        {
            double k = 1 - Math.Max(r, Math.Max(g, b));
            if (k >= 1) return [0, 0, 0, 1];
            return [(1 - r - k) / (1 - k), (1 - g - k) / (1 - k), (1 - b - k) / (1 - k), k];
        }
    }
}

public sealed class Channel(ChannelKind kind, Plane plane)
{
    public ChannelKind Kind { get; set; } = kind;
    public Plane Plane { get; set; } = plane;
    public string? Name { get; set; }
    public ChannelColor? Color { get; set; }

    /// <summary>For Alpha channels: premultiplied (associated) alpha.</summary>
    public bool AlphaAssociated { get; set; }

    /// <summary>
    /// Index of this channel in the source's Photoshop channel lists (names, DisplayInfo, IDs), if listed.
    /// Used to rebuild the lists byte-exactly when channels are removed (e.g. by --flatten).
    /// </summary>
    public int? PsListIndex { get; set; }

    /// <summary>True for process color channels (C, M, Y, K, R, G, B, Gray).</summary>
    public bool IsProcess => Kind is not (ChannelKind.Alpha or ChannelKind.Spot or ChannelKind.Mask or ChannelKind.Extra);
}

/// <summary>Raw Photoshop image resource block (8BIM).</summary>
public sealed record PhotoshopResource(ushort Id, string Name, byte[] Data);

public sealed class ImageDocument
{
    public ColorModel ColorModel { get; set; }

    /// <summary>Grayscale stored as MinIsWhite (0 = white).</summary>
    public bool MinIsWhite { get; set; }

    public List<Channel> Channels { get; } = [];

    public double DpiX { get; set; }
    public double DpiY { get; set; }
    public bool HasDpi { get; set; }

    public byte[]? IccProfile { get; set; }
    public List<PhotoshopResource> PhotoshopResources { get; set; } = [];
    public byte[]? Xmp { get; set; }

    /// <summary>Pixel geometry changed (resize/crop/...): guides, slices become stale.</summary>
    public bool GeometryChanged { get; set; }

    /// <summary>Clipping paths no longer match the image (crop/extend/rotate/flip) and must be dropped.</summary>
    public bool PathsInvalidated { get; set; }

    public SourceInfo Source { get; } = new();
    public List<string> Warnings { get; } = [];

    public int Width => Channels[0].Plane.Width;
    public int Height => Channels[0].Plane.Height;
    public int BitDepth => Channels[0].Plane.BitDepth;

    public int ProcessChannelCount => ColorModel switch
    {
        ColorModel.Gray => 1,
        ColorModel.Rgb => 3,
        _ => 4
    };

    /// <summary>DPI to use for physical units; falls back to 72 with a warning.</summary>
    public (double X, double Y) EffectiveDpi()
    {
        if (HasDpi && DpiX > 0 && DpiY > 0) return (DpiX, DpiY);
        Warn("Image has no resolution; assuming 72 dpi for physical units.");
        return (72, 72);
    }

    /// <summary>The transparency channel (TIFF ExtraSamples alpha), if any.</summary>
    public Channel? Alpha => Channels.FirstOrDefault(c => c.Kind == ChannelKind.Alpha);

    /// <summary>
    /// Value meaning "blank paper" for a channel: no ink for CMYK, white for RGB/Gray,
    /// transparent for alpha. Photoshop stores spot channels inverted (max = no ink) in every
    /// color mode, and fills mask channels with black. Unidentified extras follow the process polarity.
    /// </summary>
    public int PaperValue(Channel ch)
    {
        switch (ch.Kind)
        {
            case ChannelKind.Alpha or ChannelKind.Mask: return 0;
            case ChannelKind.Spot: return ch.Plane.MaxValue;
        }
        // Premultiplied color under zero alpha is always zero.
        if (ch.IsProcess && Alpha is { AlphaAssociated: true }) return 0;
        return ProcessPaperValue(ch.Plane.MaxValue);
    }

    /// <summary>Paper (white) value of process channels, ignoring transparency.</summary>
    public int ProcessPaperValue(int maxValue)
    {
        bool zeroIsPaper = ColorModel == ColorModel.Cmyk || (ColorModel == ColorModel.Gray && MinIsWhite);
        return zeroIsPaper ? 0 : maxValue;
    }

    public void Warn(string message)
    {
        if (!Warnings.Contains(message)) Warnings.Add(message);
    }
}

/// <summary>Facts about the source file that are reported by "info" but not needed for writing.</summary>
public sealed class SourceInfo
{
    public string Format { get; set; } = "TIFF";
    public string Compression { get; set; } = "";
    public string Planar { get; set; } = "";
    public bool Tiled { get; set; }
    public int Pages { get; set; } = 1;
    public bool HasLayers { get; set; }
    public bool BigEndian { get; set; }

    /// <summary>Resolution unit of the source: "inch", "cm" or "" (none). Output is always written in inches.</summary>
    public string ResolutionUnit { get; set; } = "";
}
