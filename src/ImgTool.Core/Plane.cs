using System.Runtime.InteropServices;

namespace ImgTool.Core;

/// <summary>
/// One image channel stored in its native bit depth (8 or 16 bit, host byte order).
/// Keeping native depth instead of float halves/quarters memory for large print files.
/// </summary>
public sealed class Plane
{
    public int Width { get; }
    public int Height { get; }
    public int BitDepth { get; }
    public byte[] Data { get; }

    public Plane(int width, int height, int bitDepth)
    {
        if (bitDepth is not (8 or 16))
            throw new ArgumentOutOfRangeException(nameof(bitDepth), "Only 8 and 16 bit channels are supported.");
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");

        long size = (long)width * height * (bitDepth / 8);
        if (size > Array.MaxLength)
            throw new UnsupportedImageException(
                $"Channel of {width}x{height} at {bitDepth} bit exceeds the 2 GB per-channel limit.");

        Width = width;
        Height = height;
        BitDepth = bitDepth;
        Data = new byte[size];
    }

    public int BytesPerSample => BitDepth / 8;
    public int MaxValue => BitDepth == 8 ? 255 : 65535;
    public int RowBytes => Width * BytesPerSample;

    public Span<byte> Row(int y) => Data.AsSpan(y * RowBytes, RowBytes);
    public Span<ushort> Row16(int y) => MemoryMarshal.Cast<byte, ushort>(Row(y));

    public void ReadRow(int y, Span<float> dst)
    {
        if (BitDepth == 8)
        {
            var src = Row(y);
            for (int x = 0; x < src.Length; x++) dst[x] = src[x];
        }
        else
        {
            var src = Row16(y);
            for (int x = 0; x < src.Length; x++) dst[x] = src[x];
        }
    }

    public void WriteRow(int y, ReadOnlySpan<float> src)
    {
        float max = MaxValue;
        if (BitDepth == 8)
        {
            var dst = Row(y);
            for (int x = 0; x < dst.Length; x++) dst[x] = (byte)Math.Clamp(MathF.Round(src[x]), 0f, max);
        }
        else
        {
            var dst = Row16(y);
            for (int x = 0; x < dst.Length; x++) dst[x] = (ushort)Math.Clamp(MathF.Round(src[x]), 0f, max);
        }
    }

    public void Fill(int value)
    {
        if (BitDepth == 8)
            Data.AsSpan().Fill((byte)value);
        else
            MemoryMarshal.Cast<byte, ushort>(Data.AsSpan()).Fill((ushort)value);
    }
}
