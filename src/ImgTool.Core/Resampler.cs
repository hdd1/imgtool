namespace ImgTool.Core;

public enum FilterType { Nearest, Box, Bilinear, Mitchell, CatmullRom, Lanczos3 }

/// <summary>
/// Separable two-pass resampler working on a single channel at a time, so it is
/// independent of the color model: CMYK, spot and alpha channels are all treated identically.
/// </summary>
public static class Resampler
{
    public static FilterType ParseFilter(string name) => name.ToLowerInvariant() switch
    {
        "nearest" or "point" => FilterType.Nearest,
        "box" or "average" => FilterType.Box,
        "bilinear" or "triangle" or "linear" => FilterType.Bilinear,
        "mitchell" => FilterType.Mitchell,
        "catmull" or "catmullrom" or "catmull-rom" or "bicubic" => FilterType.CatmullRom,
        "lanczos" or "lanczos3" => FilterType.Lanczos3,
        _ => throw new UsageException($"Unknown filter '{name}'. Use nearest, box, bilinear, mitchell, catmull, lanczos3.")
    };

    public static Plane Resize(Plane src, int dstW, int dstH, FilterType filter)
    {
        if (dstW == src.Width && dstH == src.Height) return src;

        var hWeights = ComputeWeights(src.Width, dstW, filter);
        var vWeights = ComputeWeights(src.Height, dstH, filter);
        var dst = new Plane(dstW, dstH, src.BitDepth);

        // Pick the pass order with the smaller intermediate buffer.
        if ((long)src.Height * dstW <= (long)dstH * src.Width)
            HorizontalFirst(src, dst, hWeights, vWeights);
        else
            VerticalFirst(src, dst, hWeights, vWeights);
        return dst;
    }

    private static void HorizontalFirst(Plane src, Plane dst, Contrib[] hw, Contrib[] vw)
    {
        var tmp = new float[src.Height][];
        Parallel.For(0, src.Height, () => new float[src.Width], (y, _, row) =>
        {
            src.ReadRow(y, row);
            var outRow = new float[dst.Width];
            ApplyHorizontal(row, outRow, hw);
            tmp[y] = outRow;
            return row;
        }, _ => { });

        Parallel.For(0, dst.Height, () => new float[dst.Width], (y, _, acc) =>
        {
            Array.Clear(acc);
            var c = vw[y];
            for (int k = 0; k < c.Weights.Length; k++)
            {
                float w = c.Weights[k];
                var line = tmp[c.Start + k];
                for (int x = 0; x < acc.Length; x++) acc[x] += w * line[x];
            }
            dst.WriteRow(y, acc);
            return acc;
        }, _ => { });
    }

    private static void VerticalFirst(Plane src, Plane dst, Contrib[] hw, Contrib[] vw)
    {
        var tmp = new float[dst.Height][];
        Parallel.For(0, dst.Height, () => new float[src.Width], (y, _, line) =>
        {
            var acc = new float[src.Width];
            var c = vw[y];
            for (int k = 0; k < c.Weights.Length; k++)
            {
                float w = c.Weights[k];
                src.ReadRow(c.Start + k, line);
                for (int x = 0; x < acc.Length; x++) acc[x] += w * line[x];
            }
            tmp[y] = acc;
            return line;
        }, _ => { });

        Parallel.For(0, dst.Height, () => new float[dst.Width], (y, _, outRow) =>
        {
            ApplyHorizontal(tmp[y], outRow, hw);
            dst.WriteRow(y, outRow);
            return outRow;
        }, _ => { });
    }

    private static void ApplyHorizontal(ReadOnlySpan<float> src, Span<float> dst, Contrib[] weights)
    {
        for (int x = 0; x < dst.Length; x++)
        {
            var c = weights[x];
            var s = src.Slice(c.Start, c.Weights.Length);
            float sum = 0;
            for (int k = 0; k < s.Length; k++) sum += c.Weights[k] * s[k];
            dst[x] = sum;
        }
    }

    private readonly record struct Contrib(int Start, float[] Weights);

    private static Contrib[] ComputeWeights(int srcSize, int dstSize, FilterType filter)
    {
        var (kernel, support) = Kernel(filter);
        double scale = (double)dstSize / srcSize;
        // When downscaling, stretch the kernel so every source pixel contributes (proper area coverage).
        double filterScale = Math.Max(1.0, 1.0 / scale);
        double radius = support * filterScale;
        var result = new Contrib[dstSize];

        for (int x = 0; x < dstSize; x++)
        {
            double center = (x + 0.5) / scale;
            if (filter == FilterType.Nearest)
            {
                result[x] = new Contrib(Math.Clamp((int)Math.Floor(center), 0, srcSize - 1), [1f]);
                continue;
            }

            int left = (int)Math.Floor(center - radius);
            int right = (int)Math.Ceiling(center + radius);
            int start = Math.Clamp(left, 0, srcSize - 1);
            int end = Math.Clamp(right, 0, srcSize - 1);
            var w = new double[end - start + 1];
            double sum = 0;
            for (int i = left; i <= right; i++)
            {
                double v = kernel((i + 0.5 - center) / filterScale);
                if (v == 0) continue;
                // Out-of-range taps are folded onto the edge pixel (edge replication).
                w[Math.Clamp(i, 0, srcSize - 1) - start] += v;
                sum += v;
            }

            if (sum == 0)
            {
                result[x] = new Contrib(Math.Clamp((int)Math.Floor(center), 0, srcSize - 1), [1f]);
                continue;
            }

            // Trim zero weights at both ends to keep the inner loops short.
            int a = 0, b = w.Length - 1;
            while (a < b && w[a] == 0) a++;
            while (b > a && w[b] == 0) b--;
            var weights = new float[b - a + 1];
            for (int k = 0; k < weights.Length; k++) weights[k] = (float)(w[a + k] / sum);
            result[x] = new Contrib(start + a, weights);
        }
        return result;
    }

    private static (Func<double, double> Kernel, double Support) Kernel(FilterType filter) => filter switch
    {
        FilterType.Nearest or FilterType.Box => (x => x >= -0.5 && x < 0.5 ? 1 : 0, 0.5),
        FilterType.Bilinear => (x => Math.Max(0, 1 - Math.Abs(x)), 1),
        FilterType.Mitchell => (x => Cubic(x, 1.0 / 3, 1.0 / 3), 2),
        FilterType.CatmullRom => (x => Cubic(x, 0, 0.5), 2),
        FilterType.Lanczos3 => (x => Math.Abs(x) < 3 ? Sinc(x) * Sinc(x / 3) : 0, 3),
        _ => throw new ArgumentOutOfRangeException(nameof(filter))
    };

    private static double Sinc(double x)
    {
        if (x == 0) return 1;
        x *= Math.PI;
        return Math.Sin(x) / x;
    }

    // Mitchell-Netravali family of cubic filters.
    private static double Cubic(double x, double b, double c)
    {
        x = Math.Abs(x);
        if (x < 1)
            return ((12 - 9 * b - 6 * c) * x * x * x + (-18 + 12 * b + 6 * c) * x * x + (6 - 2 * b)) / 6;
        if (x < 2)
            return ((-b - 6 * c) * x * x * x + (6 * b + 30 * c) * x * x + (-12 * b - 48 * c) * x + (8 * b + 24 * c)) / 6;
        return 0;
    }
}
