using System.Runtime.InteropServices;

namespace ImgTool.Core;

/// <summary>Lossless geometric and depth transforms on a single channel plane.</summary>
public static class Transforms
{
    public static Plane Crop(Plane src, int x, int y, int width, int height)
    {
        var dst = new Plane(width, height, src.BitDepth);
        int bps = src.BytesPerSample;
        for (int row = 0; row < height; row++)
            src.Row(y + row).Slice(x * bps, width * bps).CopyTo(dst.Row(row));
        return dst;
    }

    public static Plane Extend(Plane src, int left, int top, int right, int bottom, int fill)
    {
        var dst = new Plane(src.Width + left + right, src.Height + top + bottom, src.BitDepth);
        dst.Fill(fill);
        int bps = src.BytesPerSample;
        for (int row = 0; row < src.Height; row++)
            src.Row(row).CopyTo(dst.Row(top + row).Slice(left * bps));
        return dst;
    }

    /// <summary>Rotates clockwise by 90, 180 or 270 degrees.</summary>
    public static Plane Rotate(Plane src, int degrees) =>
        src.BitDepth == 8 ? Rotate<byte>(src, degrees) : Rotate<ushort>(src, degrees);

    private static Plane Rotate<T>(Plane src, int degrees) where T : unmanaged
    {
        int w = src.Width, h = src.Height;
        bool swap = degrees is 90 or 270;
        var dst = new Plane(swap ? h : w, swap ? w : h, src.BitDepth);
        Parallel.For(0, h, y =>
        {
            var s = MemoryMarshal.Cast<byte, T>(src.Row(y));
            switch (degrees)
            {
                case 90:
                    for (int x = 0; x < w; x++) MemoryMarshal.Cast<byte, T>(dst.Row(x))[h - 1 - y] = s[x];
                    break;
                case 180:
                    var d = MemoryMarshal.Cast<byte, T>(dst.Row(h - 1 - y));
                    for (int x = 0; x < w; x++) d[w - 1 - x] = s[x];
                    break;
                case 270:
                    for (int x = 0; x < w; x++) MemoryMarshal.Cast<byte, T>(dst.Row(w - 1 - x))[y] = s[x];
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(degrees));
            }
        });
        return dst;
    }

    public static Plane FlipHorizontal(Plane src)
    {
        var dst = new Plane(src.Width, src.Height, src.BitDepth);
        for (int y = 0; y < src.Height; y++)
        {
            if (src.BitDepth == 8)
            {
                src.Row(y).CopyTo(dst.Row(y));
                dst.Row(y).Reverse();
            }
            else
            {
                src.Row16(y).CopyTo(dst.Row16(y));
                dst.Row16(y).Reverse();
            }
        }
        return dst;
    }

    public static Plane FlipVertical(Plane src)
    {
        var dst = new Plane(src.Width, src.Height, src.BitDepth);
        for (int y = 0; y < src.Height; y++)
            src.Row(y).CopyTo(dst.Row(src.Height - 1 - y));
        return dst;
    }

    public static Plane ConvertDepth(Plane src, int bitDepth)
    {
        if (src.BitDepth == bitDepth) return src;
        var dst = new Plane(src.Width, src.Height, bitDepth);
        for (int y = 0; y < src.Height; y++)
        {
            if (bitDepth == 8)
            {
                var s = src.Row16(y);
                var d = dst.Row(y);
                for (int x = 0; x < s.Length; x++) d[x] = (byte)((s[x] + 128) / 257);
            }
            else
            {
                var s = src.Row(y);
                var d = dst.Row16(y);
                for (int x = 0; x < s.Length; x++) d[x] = (ushort)(s[x] * 257);
            }
        }
        return dst;
    }

    /// <summary>
    /// Color multiplied by straight alpha, as a 16-bit plane so 8-bit color keeps its precision
    /// at low alpha. Inverse: <see cref="Unpremultiply"/>.
    /// </summary>
    public static Plane Premultiply(Plane color, Plane alpha)
    {
        var dst = new Plane(color.Width, color.Height, 16);
        float k = 65535f / color.MaxValue / alpha.MaxValue;
        Parallel.For(0, color.Height, () => (new float[color.Width], new float[color.Width]), (y, _, buf) =>
        {
            var (c, a) = buf;
            color.ReadRow(y, c);
            alpha.ReadRow(y, a);
            for (int x = 0; x < c.Length; x++) c[x] = c[x] * a[x] * k;
            dst.WriteRow(y, c);
            return buf;
        }, _ => { });
        return dst;
    }

    /// <summary>Divides premultiplied 16-bit color by alpha back into a plane of the given depth.</summary>
    public static Plane Unpremultiply(Plane premultiplied, Plane alpha, int bitDepth)
    {
        var dst = new Plane(premultiplied.Width, premultiplied.Height, bitDepth);
        float outMax = dst.MaxValue, aMax = alpha.MaxValue;
        Parallel.For(0, dst.Height, () => (new float[dst.Width], new float[dst.Width]), (y, _, buf) =>
        {
            var (c, a) = buf;
            premultiplied.ReadRow(y, c);
            alpha.ReadRow(y, a);
            for (int x = 0; x < c.Length; x++)
                c[x] = a[x] > 0 ? Math.Min(outMax, c[x] / 65535f * aMax / a[x] * outMax) : 0;
            dst.WriteRow(y, c);
            return buf;
        }, _ => { });
        return dst;
    }
}
