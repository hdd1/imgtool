using System.Buffers.Binary;
using System.Text;

namespace ImgTool;

/// <summary>Minimal ICC header/description reader for reporting.</summary>
public static class IccInfo
{
    public static string ColorSpace(byte[] icc) =>
        icc.Length >= 20 ? Encoding.ASCII.GetString(icc, 16, 4).Trim() : "";

    public static string Description(byte[] icc)
    {
        try
        {
            if (icc.Length < 132) return "";
            int count = (int)BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(128));
            for (int i = 0; i < count && 132 + i * 12 + 12 <= icc.Length; i++)
            {
                var entry = icc.AsSpan(132 + i * 12);
                if (Encoding.ASCII.GetString(entry[..4]) != "desc") continue;
                int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
                var tag = icc.AsSpan(offset);
                string type = Encoding.ASCII.GetString(tag[..4]);
                if (type == "desc")
                {
                    int len = (int)BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
                    return Encoding.ASCII.GetString(tag.Slice(12, len)).TrimEnd('\0');
                }
                if (type == "mluc")
                {
                    int len = (int)BinaryPrimitives.ReadUInt32BigEndian(tag[20..]);
                    int strOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(tag[24..]);
                    return Encoding.BigEndianUnicode.GetString(tag.Slice(strOffset, len)).TrimEnd('\0');
                }
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Malformed profile: description is informational only.
        }
        return "";
    }
}
