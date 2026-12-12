using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using ImgTool.Core;

namespace ImgTool.Readers;

/// <summary>
/// PNG decoder: all color types (gray, RGB, palette, gray+alpha, RGBA), bit depths 1..16,
/// Adam7 interlacing, tRNS transparency, pHYs resolution, iCCP profile and XMP (iTXt).
/// Gray/RGB stay Gray/RGB, palette becomes RGB; 1/2/4 bit samples are scaled to 8 bit, 16 bit is kept.
/// Transparency becomes an unassociated alpha channel.
/// </summary>
public static class PngReader
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsPng(ReadOnlySpan<byte> header) => header.Length >= 8 && header[..8].SequenceEqual(Signature);

    private static readonly (int X, int Y, int Dx, int Dy)[] Adam7 =
        [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    public static ImageDocument Read(string path)
    {
        var file = File.ReadAllBytes(path);
        if (!IsPng(file)) throw new UnsupportedImageException($"Not a PNG file: {path}");

        int width = 0, height = 0, bitDepth = 0, colorType = -1, interlace = 0;
        byte[]? palette = null, trns = null;
        var idat = new MemoryStream();
        var doc = new ImageDocument();
        doc.Source.Format = "PNG";
        doc.Source.Compression = "Deflate";
        doc.Source.Planar = "contig";
        doc.Source.BigEndian = true;
        bool sawIhdr = false, sawIend = false;

        int pos = 8;
        while (pos + 8 <= file.Length)
        {
            int length = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos)));
            string type = Encoding.ASCII.GetString(file, pos + 4, 4);
            if ((long)pos + 12 + length > file.Length)
                throw new UnsupportedImageException($"PNG is truncated (chunk {type}).");
            var data = file.AsSpan(pos + 8, length);
            pos += 12 + length;

            switch (type)
            {
                case "IHDR":
                    if (length < 13) throw new UnsupportedImageException("PNG has a broken IHDR chunk.");
                    width = (int)BinaryPrimitives.ReadUInt32BigEndian(data);
                    height = (int)BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                    bitDepth = data[8];
                    colorType = data[9];
                    if (data[10] != 0 || data[11] != 0)
                        throw new UnsupportedImageException("PNG uses an unknown compression or filter method.");
                    interlace = data[12];
                    sawIhdr = true;
                    break;
                case "PLTE": palette = data.ToArray(); break;
                case "tRNS": trns = data.ToArray(); break;
                case "IDAT": idat.Write(data); break;
                case "pHYs" when length >= 9 && data[8] == 1:
                    double px = BinaryPrimitives.ReadUInt32BigEndian(data) * 0.0254;
                    double py = BinaryPrimitives.ReadUInt32BigEndian(data[4..]) * 0.0254;
                    if (px > 0 && py > 0)
                    {
                        // PNG stores pixels per meter; round-trip of a dpi value gives e.g. 299.9994.
                        (doc.DpiX, doc.DpiY, doc.HasDpi) = (Math.Round(px, 2), Math.Round(py, 2), true);
                        doc.Source.ResolutionUnit = "meter";
                    }
                    break;
                case "iCCP":
                    doc.IccProfile = ReadIcc(data);
                    break;
                case "iTXt":
                    doc.Xmp ??= ReadXmp(data);
                    break;
                case "IEND":
                    sawIend = true;
                    break;
                default:
                    // Unknown critical chunk (uppercase first letter): the image cannot be decoded safely.
                    if (char.IsUpper(type[0]))
                        throw new UnsupportedImageException($"PNG has an unsupported critical chunk '{type}'.");
                    break;
            }
            if (sawIend) break;
        }

        if (!sawIhdr) throw new UnsupportedImageException("PNG has no IHDR chunk.");
        if (width <= 0 || height <= 0) throw new UnsupportedImageException($"PNG has invalid size {width}x{height}.");
        int samples = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        bool depthOk = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            _ => bitDepth is 8 or 16
        };
        if (samples == 0 || !depthOk)
            throw new UnsupportedImageException($"PNG color type {colorType} with {bitDepth} bit is invalid.");
        if (interlace > 1) throw new UnsupportedImageException($"PNG interlace method {interlace} is unknown.");
        if (colorType == 3 && palette == null) throw new UnsupportedImageException("Palette PNG has no PLTE chunk.");
        if (!sawIend) doc.Warn("PNG has no IEND chunk (file may be truncated).");

        int outDepth = bitDepth == 16 ? 16 : 8;
        bool isGray = colorType is 0 or 4;
        doc.ColorModel = isGray ? ColorModel.Gray : ColorModel.Rgb;
        var process = isGray
            ? new[] { new Channel(ChannelKind.Gray, new Plane(width, height, outDepth)) }
            : new[]
            {
                new Channel(ChannelKind.Red, new Plane(width, height, outDepth)),
                new Channel(ChannelKind.Green, new Plane(width, height, outDepth)),
                new Channel(ChannelKind.Blue, new Plane(width, height, outDepth))
            };
        doc.Channels.AddRange(process);

        bool hasAlpha = colorType is 4 or 6 || (trns != null && HasTransparency(colorType, trns, palette));
        Plane? alpha = null;
        if (hasAlpha)
        {
            alpha = new Plane(width, height, outDepth);
            doc.Channels.Add(new Channel(ChannelKind.Alpha, alpha) { AlphaAssociated = false });
        }

        var planes = doc.Channels.Select(c => c.Plane).ToArray();
        var sink = new Sink(planes, outDepth, colorType, bitDepth, palette, hasAlpha ? trns : null);

        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        int bitsPerPixel = samples * bitDepth;
        int bpp = Math.Max(1, bitsPerPixel / 8);
        try
        {
            if (interlace == 0)
                DecodePass(z, width, height, bitsPerPixel, bpp, (row, y) => sink.Put(row, 0, y, 1, width));
            else
                foreach (var (sx, sy, dx, dy) in Adam7)
                {
                    int pw = (width - sx + dx - 1) / dx, ph = (height - sy + dy - 1) / dy;
                    if (pw == 0 || ph == 0) continue;
                    DecodePass(z, pw, ph, bitsPerPixel, bpp, (row, j) => sink.Put(row, sx, sy + j * dy, dx, pw));
                }
        }
        catch (InvalidDataException ex)
        {
            throw new UnsupportedImageException($"PNG image data is corrupt: {ex.Message}");
        }

        if (sink.PaletteOverflow) doc.Warn("PNG palette index out of range; such pixels are black.");
        return doc;
    }

    private static bool HasTransparency(int colorType, byte[] trns, byte[]? palette) => colorType switch
    {
        3 => trns.Take(palette!.Length / 3).Any(a => a != 255),
        0 => trns.Length >= 2,
        2 => trns.Length >= 6,
        _ => false
    };

    private static void DecodePass(Stream z, int w, int h, int bitsPerPixel, int bpp, Action<byte[], int> onRow)
    {
        int rowBytes = (int)(((long)w * bitsPerPixel + 7) / 8);
        var cur = new byte[rowBytes];
        var prev = new byte[rowBytes];
        Span<byte> filter = stackalloc byte[1];
        for (int y = 0; y < h; y++)
        {
            ReadExactly(z, filter);
            ReadExactly(z, cur);
            Unfilter(filter[0], cur, prev, bpp);
            onRow(cur, y);
            (cur, prev) = (prev, cur);
        }
    }

    private static void ReadExactly(Stream s, Span<byte> buf)
    {
        while (buf.Length > 0)
        {
            int n = s.Read(buf);
            if (n == 0) throw new UnsupportedImageException("PNG image data is truncated.");
            buf = buf[n..];
        }
    }

    private static void Unfilter(byte type, byte[] cur, byte[] prev, int bpp)
    {
        int n = cur.Length;
        switch (type)
        {
            case 0: break;
            case 1:
                for (int i = bpp; i < n; i++) cur[i] += cur[i - bpp];
                break;
            case 2:
                for (int i = 0; i < n; i++) cur[i] += prev[i];
                break;
            case 3:
                for (int i = 0; i < n; i++)
                    cur[i] += (byte)(((i >= bpp ? cur[i - bpp] : 0) + prev[i]) >> 1);
                break;
            case 4:
                for (int i = 0; i < n; i++)
                {
                    int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                    int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    cur[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
                }
                break;
            default:
                throw new UnsupportedImageException($"PNG uses unknown filter type {type}.");
        }
    }

    /// <summary>Writes decoded rows into the channel planes.</summary>
    private sealed class Sink
    {
        private readonly Plane[] _planes;
        private readonly int _outDepth, _colorType, _bitDepth, _width;
        private readonly byte[]? _palette, _trns;
        private readonly int _key0 = -1, _key1 = -1, _key2 = -1;
        public bool PaletteOverflow { get; private set; }

        public Sink(Plane[] planes, int outDepth, int colorType, int bitDepth, byte[]? palette, byte[]? trns)
        {
            (_planes, _outDepth, _colorType, _bitDepth, _palette, _trns) = (planes, outDepth, colorType, bitDepth, palette, trns);
            _width = planes[0].Width;
            if (trns != null && colorType == 0) _key0 = BinaryPrimitives.ReadUInt16BigEndian(trns);
            if (trns != null && colorType == 2)
            {
                _key0 = BinaryPrimitives.ReadUInt16BigEndian(trns);
                _key1 = BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(2));
                _key2 = BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(4));
            }
        }

        private int Sample(byte[] row, int index)
        {
            switch (_bitDepth)
            {
                case 16: return (row[index * 2] << 8) | row[index * 2 + 1];
                case 8: return row[index];
                default:
                    int bit = index * _bitDepth;
                    int shift = 8 - _bitDepth - (bit & 7);
                    return (row[bit >> 3] >> shift) & ((1 << _bitDepth) - 1);
            }
        }

        private void Set(int c, int x, int y, int v)
        {
            var p = _planes[c];
            if (_outDepth == 8) p.Data[y * _width + x] = (byte)v;
            else MemoryMarshal.Cast<byte, ushort>(p.Data.AsSpan())[y * _width + x] = (ushort)v;
        }

        public void Put(byte[] row, int x0, int y, int dx, int count)
        {
            int max = (1 << _bitDepth) - 1;
            int outMax = _outDepth == 8 ? 255 : 65535;
            for (int i = 0; i < count; i++)
            {
                int x = x0 + i * dx;
                switch (_colorType)
                {
                    case 0:
                    {
                        int g = Sample(row, i);
                        Set(0, x, y, _bitDepth < 8 ? g * 255 / max : g);
                        if (_trns != null) Set(1, x, y, g == _key0 ? 0 : outMax);
                        break;
                    }
                    case 2:
                    {
                        int r = Sample(row, i * 3), g = Sample(row, i * 3 + 1), b = Sample(row, i * 3 + 2);
                        Set(0, x, y, r);
                        Set(1, x, y, g);
                        Set(2, x, y, b);
                        if (_trns != null) Set(3, x, y, r == _key0 && g == _key1 && b == _key2 ? 0 : outMax);
                        break;
                    }
                    case 3:
                    {
                        int idx = Sample(row, i);
                        if (idx * 3 + 2 < _palette!.Length)
                        {
                            Set(0, x, y, _palette[idx * 3]);
                            Set(1, x, y, _palette[idx * 3 + 1]);
                            Set(2, x, y, _palette[idx * 3 + 2]);
                        }
                        else PaletteOverflow = true;
                        if (_trns != null) Set(3, x, y, idx < _trns.Length ? _trns[idx] : 255);
                        break;
                    }
                    case 4:
                        Set(0, x, y, Sample(row, i * 2));
                        Set(1, x, y, Sample(row, i * 2 + 1));
                        break;
                    case 6:
                        for (int c = 0; c < 4; c++) Set(c, x, y, Sample(row, i * 4 + c));
                        break;
                }
            }
        }
    }

    private static byte[]? ReadIcc(ReadOnlySpan<byte> data)
    {
        int nul = data.IndexOf((byte)0);
        if (nul < 0 || nul + 2 > data.Length || data[nul + 1] != 0) return null;
        try { return Inflate(data[(nul + 2)..]); }
        catch (InvalidDataException) { return null; }
    }

    private static byte[]? ReadXmp(ReadOnlySpan<byte> data)
    {
        int nul = data.IndexOf((byte)0);
        if (nul < 0 || Encoding.Latin1.GetString(data[..nul]) != "XML:com.adobe.xmp" || nul + 3 > data.Length) return null;
        bool compressed = data[nul + 1] == 1;
        var rest = data[(nul + 3)..];
        for (int skip = 0; skip < 2; skip++) // language tag, translated keyword
        {
            int z = rest.IndexOf((byte)0);
            if (z < 0) return null;
            rest = rest[(z + 1)..];
        }
        try { return compressed ? Inflate(rest) : rest.ToArray(); }
        catch (InvalidDataException) { return null; }
    }

    private static byte[] Inflate(ReadOnlySpan<byte> data)
    {
        using var z = new ZLibStream(new MemoryStream(data.ToArray()), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        z.CopyTo(ms);
        return ms.ToArray();
    }
}
