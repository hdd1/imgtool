using System.Buffers.Binary;
using System.Text;
using ImgTool.Core;

namespace ImgTool.Tiff;

/// <summary>
/// Parser/serializer for Photoshop Image Resource blocks (TIFF tag 34377, "8BIM" blocks).
/// </summary>
public static class PhotoshopResources
{
    public const ushort ResolutionInfo = 0x03ED;
    public const ushort AlphaNames = 0x03EE;
    public const ushort DisplayInfoLegacy = 0x03EF;
    public const ushort GridAndGuides = 0x0408;
    public const ushort ThumbnailLegacy = 0x0409;
    public const ushort Thumbnail = 0x040C;
    public const ushort UnicodeAlphaNames = 0x0415;
    public const ushort Slices = 0x041A;
    public const ushort DisplayInfo = 0x0435;
    public const ushort ChannelIds = 0x041D;
    public const ushort LayerGroups = 0x0402;
    public const ushort LayerSelectionIds = 0x042D;
    public const ushort LayerGroupsEnabled = 0x0430;
    public const ushort FirstPath = 2000;
    public const ushort LastPath = 2997;
    public const ushort ClippingPathName = 2999;

    public static bool IsPath(ushort id) => id is >= FirstPath and <= LastPath or ClippingPathName;

    public static List<PhotoshopResource> Parse(byte[] data)
    {
        var result = new List<PhotoshopResource>();
        int pos = 0;
        while (pos + 12 <= data.Length)
        {
            string sig = Encoding.ASCII.GetString(data, pos, 4);
            if (sig is not ("8BIM" or "MeSa" or "AgHg" or "PHUT" or "DCSR")) break;
            pos += 4;
            ushort id = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
            pos += 2;
            int nameLen = data[pos];
            string name = Encoding.Latin1.GetString(data, pos + 1, Math.Min(nameLen, data.Length - pos - 1));
            pos += 1 + nameLen;
            if ((1 + nameLen) % 2 == 1) pos++;
            if (pos + 4 > data.Length) break;
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            pos += 4;
            if (size < 0 || pos + size > data.Length) break;
            result.Add(new PhotoshopResource(id, name, data.AsSpan(pos, size).ToArray()));
            pos += size + (size & 1);
        }
        return result;
    }

    public static byte[] Serialize(IEnumerable<PhotoshopResource> resources)
    {
        using var ms = new MemoryStream();
        Span<byte> buf = stackalloc byte[4];
        foreach (var r in resources)
        {
            ms.Write("8BIM"u8);
            BinaryPrimitives.WriteUInt16BigEndian(buf, r.Id);
            ms.Write(buf[..2]);
            var name = Encoding.Latin1.GetBytes(r.Name);
            int nameLen = Math.Min(name.Length, 255);
            ms.WriteByte((byte)nameLen);
            ms.Write(name, 0, nameLen);
            if ((1 + nameLen) % 2 == 1) ms.WriteByte(0);
            BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)r.Data.Length);
            ms.Write(buf);
            ms.Write(r.Data);
            if ((r.Data.Length & 1) == 1) ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    /// <summary>Names of extra channels, preferring the Unicode resource.</summary>
    public static List<string> ReadChannelNames(IReadOnlyList<PhotoshopResource> resources)
    {
        var names = new List<string>();
        var unicode = resources.FirstOrDefault(r => r.Id == UnicodeAlphaNames);
        if (unicode != null)
        {
            var d = unicode.Data;
            int pos = 0;
            while (pos + 4 <= d.Length)
            {
                int count = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(pos));
                pos += 4;
                if (count < 0 || pos + count * 2 > d.Length) break;
                names.Add(Encoding.BigEndianUnicode.GetString(d, pos, count * 2).TrimEnd('\0'));
                pos += count * 2;
            }
            if (names.Count > 0) return names;
        }

        var pascal = resources.FirstOrDefault(r => r.Id == AlphaNames);
        if (pascal != null)
        {
            var d = pascal.Data;
            int pos = 0;
            while (pos < d.Length)
            {
                int len = d[pos];
                if (pos + 1 + len > d.Length) break;
                names.Add(Encoding.Latin1.GetString(d, pos + 1, len));
                pos += 1 + len;
            }
        }
        return names;
    }

    /// <summary>Per extra channel display info: color, opacity (solidity) and kind (0/1 = alpha, 2 = spot).</summary>
    public static List<(ChannelColor Color, int Kind)> ReadDisplayInfo(IReadOnlyList<PhotoshopResource> resources)
    {
        var list = new List<(ChannelColor, int)>();
        var modern = resources.FirstOrDefault(r => r.Id == DisplayInfo);
        if (modern != null)
        {
            // 4 byte version, then 13 bytes per channel.
            for (int pos = 4; pos + 13 <= modern.Data.Length; pos += 13)
                list.Add(ReadEntry(modern.Data.AsSpan(pos)));
            return list;
        }
        var legacy = resources.FirstOrDefault(r => r.Id == DisplayInfoLegacy);
        if (legacy != null)
        {
            // 14 bytes per channel (13 + padding byte).
            for (int pos = 0; pos + 14 <= legacy.Data.Length; pos += 14)
                list.Add(ReadEntry(legacy.Data.AsSpan(pos)));
        }
        return list;

        static (ChannelColor, int) ReadEntry(ReadOnlySpan<byte> d)
        {
            ushort space = BinaryPrimitives.ReadUInt16BigEndian(d);
            var comps = new ushort[4];
            for (int i = 0; i < 4; i++) comps[i] = BinaryPrimitives.ReadUInt16BigEndian(d[(2 + i * 2)..]);
            int opacity = BinaryPrimitives.ReadUInt16BigEndian(d[10..]);
            return (new ChannelColor(space, comps, opacity), d[12]);
        }
    }

    public static byte[] BuildDisplayInfo(IEnumerable<(ChannelColor Color, int Kind)> entries)
    {
        using var ms = new MemoryStream();
        Span<byte> e = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(e, 1);
        ms.Write(e[..4]);
        foreach (var (color, kind) in entries)
        {
            BinaryPrimitives.WriteUInt16BigEndian(e, color.ColorSpace);
            for (int i = 0; i < 4; i++) BinaryPrimitives.WriteUInt16BigEndian(e[(2 + i * 2)..], color.Components[i]);
            BinaryPrimitives.WriteUInt16BigEndian(e[10..], (ushort)color.Opacity);
            e[12] = (byte)kind;
            ms.Write(e);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Splits a per-channel list resource into its header and raw per-channel entries,
    /// so entries can be dropped without re-encoding (names keep their original code page).
    /// </summary>
    private static (byte[] Header, List<byte[]> Entries)? SplitChannelList(ushort id, byte[] d)
    {
        var entries = new List<byte[]>();
        int pos = 0, header = 0;
        switch (id)
        {
            case AlphaNames:
                while (pos < d.Length && pos + 1 + d[pos] <= d.Length)
                {
                    entries.Add(d[pos..(pos + 1 + d[pos])]);
                    pos += 1 + d[pos];
                }
                break;
            case UnicodeAlphaNames:
                while (pos + 4 <= d.Length)
                {
                    int size = 4 + 2 * (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(pos));
                    if (size < 4 || pos + size > d.Length) break;
                    entries.Add(d[pos..(pos + size)]);
                    pos += size;
                }
                break;
            case DisplayInfo or DisplayInfoLegacy or ChannelIds:
                header = pos = id == DisplayInfo ? 4 : 0;
                int step = id switch { DisplayInfo => 13, DisplayInfoLegacy => 14, _ => 4 };
                for (; pos + step <= d.Length; pos += step) entries.Add(d[pos..(pos + step)]);
                break;
            default:
                return null;
        }
        return (d[..header], entries);
    }

    /// <summary>
    /// Keeps only the list entries of channels that are actually written, in channel order, so
    /// names/colors stay aligned after channels are removed. Returns null to drop the resource.
    /// </summary>
    private static byte[]? RebuildChannelList(ushort id, byte[] original, IReadOnlyList<int> keep)
    {
        var split = SplitChannelList(id, original);
        if (split == null) return original;
        var (header, entries) = split.Value;
        if (keep.Count == entries.Count && keep.Select((k, i) => k == i).All(b => b)) return original;
        var selected = keep.Where(k => k < entries.Count).Select(k => entries[k]).ToList();
        if (selected.Count == 0) return null;
        return [.. header, .. selected.SelectMany(e => e)];
    }

    public static byte[] BuildUnicodeNames(IEnumerable<string> names)
    {
        using var ms = new MemoryStream();
        Span<byte> len = stackalloc byte[4];
        foreach (var n in names)
        {
            var s = n + "\0";
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)s.Length);
            ms.Write(len);
            ms.Write(Encoding.BigEndianUnicode.GetBytes(s));
        }
        return ms.ToArray();
    }

    public static (double X, double Y)? ReadResolution(IReadOnlyList<PhotoshopResource> resources)
    {
        var r = resources.FirstOrDefault(r => r.Id == ResolutionInfo);
        if (r == null || r.Data.Length < 16) return null;
        return (BinaryPrimitives.ReadInt32BigEndian(r.Data) / 65536.0,
            BinaryPrimitives.ReadInt32BigEndian(r.Data.AsSpan(8)) / 65536.0);
    }

    /// <summary>
    /// ResolutionInfo stores pixels per inch as 16.16 fixed point regardless of display unit.
    /// The display unit is set to pixels/inch, so Photoshop shows the resolution in dpi.
    /// </summary>
    public static byte[] UpdateResolution(byte[] data, double dpiX, double dpiY)
    {
        var copy = (byte[])data.Clone();
        BinaryPrimitives.WriteInt32BigEndian(copy, (int)Math.Round(dpiX * 65536));
        BinaryPrimitives.WriteInt16BigEndian(copy.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(8), (int)Math.Round(dpiY * 65536));
        BinaryPrimitives.WriteInt16BigEndian(copy.AsSpan(12), 1);
        return copy;
    }

    /// <summary>
    /// Resources to write for the processed document: thumbnails are always dropped,
    /// guides/slices when geometry changed, paths when they no longer match, resolution updated.
    /// </summary>
    public static List<PhotoshopResource> PrepareForWrite(ImageDocument doc)
    {
        var result = new List<PhotoshopResource>();
        var keep = doc.Channels.Where(c => c.PsListIndex != null).Select(c => c.PsListIndex!.Value).ToList();
        foreach (var r in doc.PhotoshopResources)
        {
            if (r.Id is ThumbnailLegacy or Thumbnail) continue;
            if (doc.GeometryChanged && r.Id is GridAndGuides or Slices) continue;
            if (doc.PathsInvalidated && IsPath(r.Id)) continue;
            // Layer data is discarded, so per-layer resources no longer refer to anything.
            if (doc.Source.HasLayers && r.Id is LayerGroups or LayerSelectionIds or LayerGroupsEnabled) continue;
            if (r.Id is AlphaNames or UnicodeAlphaNames or DisplayInfo or DisplayInfoLegacy or ChannelIds)
            {
                var data = RebuildChannelList(r.Id, r.Data, keep);
                if (data != null) result.Add(r with { Data = data });
                continue;
            }
            if (r.Id == ResolutionInfo && r.Data.Length >= 16 && doc.HasDpi)
            {
                result.Add(r with { Data = UpdateResolution(r.Data, doc.DpiX, doc.DpiY) });
                continue;
            }
            result.Add(r);
        }
        return result;
    }
}
