using System.Buffers.Binary;
using System.IO.Compression;
using ImgTool.Tiff;

namespace ImgTool.Tests;

/// <summary>TIFFs assembled byte by byte, to test the reader independently of LibTiff.Net's writer.</summary>
public class HandmadeTiffTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reads_16bit_deflate_with_predictor(bool bigEndian)
    {
        ushort[,] px = { { 1000, 1300, 1200, 65000 }, { 5, 60000, 0, 7 } };
        int w = 4, h = 2;

        // Horizontal differencing, then serialize in file byte order, then deflate.
        var raw = new byte[w * h * 2];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            ushort v = (ushort)(px[y, x] - (x > 0 ? px[y, x - 1] : 0));
            var span = raw.AsSpan((y * w + x) * 2);
            if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(span, v);
            else BinaryPrimitives.WriteUInt16LittleEndian(span, v);
        }
        using var zms = new MemoryStream();
        using (var z = new ZLibStream(zms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);
        var data = zms.ToArray();

        var entries = new (ushort Tag, ushort Type, uint Value)[]
        {
            (256, 3, (uint)w), (257, 3, (uint)h), (258, 3, 16), (259, 3, 8), (262, 3, 1),
            (273, 4, 0 /* patched */), (277, 3, 1), (278, 3, (uint)h), (279, 4, (uint)data.Length), (317, 3, 2)
        };
        int ifdSize = 2 + entries.Length * 12 + 4;
        uint dataOffset = (uint)(8 + ifdSize);

        var file = new byte[dataOffset + data.Length];
        file[0] = file[1] = (byte)(bigEndian ? 'M' : 'I');
        Put16(file, 2, 42);
        Put32(file, 4, 8);
        Put16(file, 8, (ushort)entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            var (tag, type, value) = entries[i];
            if (tag == 273) value = dataOffset;
            int o = 10 + i * 12;
            Put16(file, o, tag);
            Put16(file, o + 2, type);
            Put32(file, o + 4, 1);
            if (type == 3) Put16(file, o + 8, (ushort)value); // SHORT is left-justified in the value field
            else Put32(file, o + 8, value);
        }
        data.CopyTo(file, (int)dataOffset);

        using var dir = new TempDir();
        File.WriteAllBytes(dir.File("hand.tif"), file);
        var doc = TiffReader.Read(dir.File("hand.tif"));
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            Assert.Equal(px[y, x], doc.Channels[0].Plane.Row16(y)[x]);

        void Put16(byte[] b, int o, ushort v)
        {
            if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o), v);
            else BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);
        }

        void Put32(byte[] b, int o, uint v)
        {
            if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v);
            else BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
        }
    }
}
