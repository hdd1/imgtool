using ImgTool.Core;
using ImgTool.Tiff;

namespace ImgTool;

public enum ResizeMode { Fit, Fill, Exact }

/// <summary>Global settings; the last value given on the command line wins.</summary>
public sealed class Settings
{
    public FilterType Filter { get; set; } = FilterType.Lanczos3;
    public ResizeMode Mode { get; set; } = ResizeMode.Fit;
    public TiffCompression Compression { get; set; } = TiffCompression.Lzw;
    /// <summary>Output bit depth; null = default (8 bit).</summary>
    public int? Depth { get; set; }
    public int Quality { get; set; } = 90;
    public double[]? ExtendFill { get; set; }
}

public interface IOperation
{
    void Apply(ImageDocument doc, Settings settings);
}

public sealed record ResizeOp(Length? Width, Length? Height) : IOperation
{
    public void Apply(ImageDocument doc, Settings settings)
    {
        bool physical = Width?.IsPhysical == true || Height?.IsPhysical == true;
        var (dpiX, dpiY) = physical ? doc.EffectiveDpi() : (doc.DpiX, doc.DpiY);
        double? w = Width?.ToPixels(dpiX, doc.Width);
        double? h = Height?.ToPixels(dpiY, doc.Height);

        double tw, th;
        if (w is null) { th = h!.Value; tw = doc.Width * th / doc.Height; }
        else if (h is null) { tw = w.Value; th = doc.Height * tw / doc.Width; }
        else if (settings.Mode == ResizeMode.Exact) { tw = w.Value; th = h.Value; }
        else
        {
            double sx = w.Value / doc.Width, sy = h.Value / doc.Height;
            double s = settings.Mode == ResizeMode.Fit ? Math.Min(sx, sy) : Math.Max(sx, sy);
            tw = doc.Width * s;
            th = doc.Height * s;
        }
        ImageOps.Resize(doc, ToPixels(tw), ToPixels(th), settings.Filter);
    }

    internal static int ToPixels(double v) => Math.Max(1, (int)Math.Round(v, MidpointRounding.AwayFromZero));
}

/// <summary>Sets resolution; with Resample the physical size is kept and pixels are recomputed.</summary>
public sealed record DpiOp(double Dpi, bool Resample) : IOperation
{
    public void Apply(ImageDocument doc, Settings settings)
    {
        if (Resample)
        {
            var (dpiX, dpiY) = doc.EffectiveDpi();
            ImageOps.Resize(doc, ResizeOp.ToPixels(doc.Width * Dpi / dpiX), ResizeOp.ToPixels(doc.Height * Dpi / dpiY),
                settings.Filter);
        }
        doc.DpiX = doc.DpiY = Dpi;
        doc.HasDpi = true;
    }
}

public sealed record CropOp(Length Width, Length Height, Length X, Length Y) : IOperation
{
    public void Apply(ImageDocument doc, Settings settings)
    {
        bool physical = Width.IsPhysical || Height.IsPhysical || X.IsPhysical || Y.IsPhysical;
        var (dpiX, dpiY) = physical ? doc.EffectiveDpi() : (doc.DpiX, doc.DpiY);
        int x = (int)Math.Round(X.ToPixels(dpiX, doc.Width));
        int y = (int)Math.Round(Y.ToPixels(dpiY, doc.Height));
        int w = (int)Math.Round(Width.ToPixels(dpiX, doc.Width));
        int h = (int)Math.Round(Height.ToPixels(dpiY, doc.Height));

        // Clip to the image like ImageMagick does.
        w = Math.Min(w, doc.Width - x);
        h = Math.Min(h, doc.Height - y);
        if (x >= doc.Width || y >= doc.Height || w <= 0 || h <= 0)
            throw new UsageException($"Crop area is outside of the {doc.Width}x{doc.Height} image.");
        if (x == 0 && y == 0 && w == doc.Width && h == doc.Height) return;

        foreach (var ch in doc.Channels) ch.Plane = Transforms.Crop(ch.Plane, x, y, w, h);
        ImageOps.GeometryChanged(doc, pathsInvalid: true);
    }
}

public sealed record ExtendOp(Length Top, Length Right, Length Bottom, Length Left) : IOperation
{
    public void Apply(ImageDocument doc, Settings settings)
    {
        bool physical = Top.IsPhysical || Right.IsPhysical || Bottom.IsPhysical || Left.IsPhysical;
        var (dpiX, dpiY) = physical ? doc.EffectiveDpi() : (doc.DpiX, doc.DpiY);
        int t = (int)Math.Round(Top.ToPixels(dpiY, doc.Height));
        int r = (int)Math.Round(Right.ToPixels(dpiX, doc.Width));
        int b = (int)Math.Round(Bottom.ToPixels(dpiY, doc.Height));
        int l = (int)Math.Round(Left.ToPixels(dpiX, doc.Width));
        if (t + r + b + l == 0) return;

        var fill = settings.ExtendFill;
        if (fill != null && fill.Length != 1 && fill.Length != doc.Channels.Count)
            throw new UsageException($"--extend-fill needs 1 or {doc.Channels.Count} values for this image, got {fill.Length}.");

        for (int i = 0; i < doc.Channels.Count; i++)
        {
            var ch = doc.Channels[i];
            int value = fill == null
                ? doc.PaperValue(ch)
                : (int)Math.Round(Math.Clamp(fill[fill.Length == 1 ? 0 : i], 0, 100) / 100 * ch.Plane.MaxValue);
            ch.Plane = Transforms.Extend(ch.Plane, l, t, r, b, value);
        }
        ImageOps.GeometryChanged(doc, pathsInvalid: true);
    }
}

public sealed record RotateOp(int Degrees) : IOperation
{
    public void Apply(ImageDocument doc, Settings settings)
    {
        foreach (var ch in doc.Channels) ch.Plane = Transforms.Rotate(ch.Plane, Degrees);
        if (Degrees != 180) (doc.DpiX, doc.DpiY) = (doc.DpiY, doc.DpiX);
        ImageOps.GeometryChanged(doc, pathsInvalid: true);
    }
}

public sealed record FlipOp(bool Horizontal) : IOperation
{
    public void Apply(ImageDocument doc, Settings settings)
    {
        foreach (var ch in doc.Channels)
            ch.Plane = Horizontal ? Transforms.FlipHorizontal(ch.Plane) : Transforms.FlipVertical(ch.Plane);
        ImageOps.GeometryChanged(doc, pathsInvalid: true);
    }
}

/// <summary>Composites the image over white paper and removes the transparency channel.</summary>
public sealed record FlattenOp : IOperation
{
    public void Apply(ImageDocument doc, Settings settings) => ImageOps.Flatten(doc);
}

public static class ImageOps
{
    /// <summary>
    /// Mattes process channels over paper white using the transparency channel, then removes it.
    /// Spot and mask channels are document-level in Photoshop and are not affected by transparency.
    /// </summary>
    public static bool Flatten(ImageDocument doc)
    {
        var alpha = doc.Alpha;
        if (alpha == null) return false;

        var a = alpha.Plane;
        float max = a.MaxValue;
        float paper = doc.ProcessPaperValue(a.MaxValue);
        bool associated = alpha.AlphaAssociated;
        var process = doc.Channels.Take(doc.ProcessChannelCount).ToList();

        Parallel.For(0, a.Height, () => (new float[a.Width], new float[a.Width]), (y, _, buf) =>
        {
            var (av, cv) = buf;
            a.ReadRow(y, av);
            foreach (var ch in process)
            {
                ch.Plane.ReadRow(y, cv);
                for (int x = 0; x < cv.Length; x++)
                {
                    float t = av[x] / max;
                    cv[x] = (associated ? cv[x] : cv[x] * t) + paper * (1 - t);
                }
                ch.Plane.WriteRow(y, cv);
            }
            return buf;
        }, _ => { });

        doc.Channels.RemoveAll(c => c.Kind == ChannelKind.Alpha);
        return true;
    }

    public static void Resize(ImageDocument doc, int width, int height, FilterType filter)
    {
        if (width == doc.Width && height == doc.Height) return;
        // With straight (unassociated) alpha the color of transparent pixels is arbitrary (often black);
        // resampling it as is gives dark fringes at the edges, so color is premultiplied for resampling.
        var alpha = doc.Alpha;
        int depth = doc.BitDepth;
        var straight = alpha is { AlphaAssociated: false } ? doc.Channels.Take(doc.ProcessChannelCount).ToList() : [];
        foreach (var ch in straight) ch.Plane = Transforms.Premultiply(ch.Plane, alpha!.Plane);
        // Channels are processed one after another to bound peak memory.
        foreach (var ch in doc.Channels) ch.Plane = Resampler.Resize(ch.Plane, width, height, filter);
        foreach (var ch in straight) ch.Plane = Transforms.Unpremultiply(ch.Plane, alpha!.Plane, depth);
        // Photoshop path coordinates are relative to the image size, so paths stay valid.
        GeometryChanged(doc, pathsInvalid: false);
    }

    public static void GeometryChanged(ImageDocument doc, bool pathsInvalid)
    {
        doc.GeometryChanged = true;
        if (!pathsInvalid || doc.PathsInvalidated) return;
        doc.PathsInvalidated = true;
        if (doc.PhotoshopResources.Any(r => PhotoshopResources.IsPath(r.Id)))
            doc.Warn("Clipping paths are removed: they are not yet transformed by crop/extend/rotate/flip.");
    }

    public static void ConvertDepth(ImageDocument doc, int depth)
    {
        foreach (var ch in doc.Channels) ch.Plane = Transforms.ConvertDepth(ch.Plane, depth);
    }
}
