using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ImgTool.Core;

namespace ImgTool.Writers;

/// <summary>PNG encoder (Gray/RGB, optional alpha, 8/16 bit) with DPI (pHYs) and ICC (iCCP).</summary>
public static class PngWriter
{
    public static void Write(ImageDocument doc, string path)
    {
        if (doc.ColorModel == ColorModel.Cmyk)
            throw new UsageException("PNG cannot store CMYK. Write TIFF or JPEG instead.");

        var channels = doc.Channels.Take(doc.ProcessChannelCount).ToList();
        var alpha = doc.Channels.FirstOrDefault(c => c.Kind == ChannelKind.Alpha);
        if (alpha != null) channels.Add(alpha);
        if (doc.Channels.Count > channels.Count)
            doc.Warn($"PNG output drops {doc.Channels.Count - channels.Count} spot/mask channel(s).");

        int depth = doc.BitDepth, bytes = depth / 8, n = channels.Count;
        byte colorType = (doc.ColorModel, alpha != null) switch
        {
            (ColorModel.Gray, false) => 0,
            (ColorModel.Gray, true) => 4,
            (_, false) => 2,
            _ => 6
        };

        using var fs = File.Create(path);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, doc.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), doc.Height);
        ihdr[8] = (byte)depth;
        ihdr[9] = colorType;
        WriteChunk(fs, "IHDR", ihdr);

        if (doc.HasDpi)
        {
            var phys = new byte[9];
            BinaryPrimitives.WriteUInt32BigEndian(phys, (uint)Math.Round(doc.DpiX / 0.0254));
            BinaryPrimitives.WriteUInt32BigEndian(phys.AsSpan(4), (uint)Math.Round(doc.DpiY / 0.0254));
            phys[8] = 1; // meters
            WriteChunk(fs, "pHYs", phys);
        }

        if (doc.IccProfile is { } icc && IccInfo.ColorSpace(icc) is "RGB" or "GRAY"
            && (IccInfo.ColorSpace(icc) == "GRAY") == (doc.ColorModel == ColorModel.Gray))
        {
            using var ms = new MemoryStream();
            ms.Write("ICC Profile\0\0"u8); // name, terminator, compression method 0
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(icc);
            WriteChunk(fs, "iCCP", ms.ToArray());
        }

        using (var idat = new MemoryStream())
        {
            using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
            {
                int stride = doc.Width * n * bytes;
                var row = new byte[stride + 1];
                var prev = new byte[stride + 1];
                var filtered = new byte[stride + 1];
                // PNG alpha is unassociated: premultiplied color is divided back by alpha.
                bool unpremultiply = alpha is { AlphaAssociated: true };
                int max = doc.Channels[0].Plane.MaxValue;
                var alphaRow = new float[doc.Width];
                var values = new float[doc.Width];
                for (int y = 0; y < doc.Height; y++)
                {
                    if (unpremultiply) alpha!.Plane.ReadRow(y, alphaRow);
                    for (int c = 0; c < n; c++)
                    {
                        var ch = channels[c];
                        bool invert = doc.MinIsWhite && ch.IsProcess;
                        ch.Plane.ReadRow(y, values);
                        for (int x = 0; x < doc.Width; x++)
                        {
                            float v = values[x];
                            if (unpremultiply && ch.IsProcess)
                                v = alphaRow[x] > 0 ? Math.Min(max, v * max / alphaRow[x]) : 0;
                            int iv = (int)MathF.Round(invert ? max - v : v);
                            int di = 1 + (x * n + c) * bytes;
                            if (bytes == 1) row[di] = (byte)iv;
                            else BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(di), (ushort)iv); // PNG is big-endian
                        }
                    }
                    // "Up" filter: cheap and effective for photographic content.
                    filtered[0] = 2;
                    for (int i = 1; i <= stride; i++) filtered[i] = (byte)(row[i] - prev[i]);
                    z.Write(filtered);
                    (row, prev) = (prev, row);
                }
            }
            WriteChunk(fs, "IDAT", idat.ToArray());
        }
        WriteChunk(fs, "IEND", []);
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)data.Length);
        s.Write(buf);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        uint crc = Crc32(typeBytes, 0xFFFFFFFF);
        crc = Crc32(data, crc) ^ 0xFFFFFFFF;
        BinaryPrimitives.WriteUInt32BigEndian(buf, crc);
        s.Write(buf);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(ReadOnlySpan<byte> data, uint crc)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
