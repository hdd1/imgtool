using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using ImgTool.Core;
using ImgTool.Tiff;

namespace ImgTool;

/// <summary>Reports file properties so Switch can route jobs (color model, spot channels, DPI, ...).</summary>
public static class InfoCommand
{
    private sealed record ChannelRow(int Index, string Kind, string Name, string? Color, int? Solidity);

    public static string Render(string path, ImageDocument doc, string format)
    {
        var inv = CultureInfo.InvariantCulture;
        var (dpiX, dpiY) = doc.HasDpi ? (doc.DpiX, doc.DpiY) : (0, 0);
        var props = new List<(string Key, object Value)>
        {
            ("file", Path.GetFileName(path)),
            ("format", doc.Source.Format),
            ("width", doc.Width),
            ("height", doc.Height),
            ("bitDepth", doc.BitDepth),
            ("colorModel", doc.ColorModel.ToString().ToUpperInvariant()),
            ("channels", doc.Channels.Count),
            ("spotChannels", doc.Channels.Count(c => c.Kind == ChannelKind.Spot)),
            ("maskChannels", doc.Channels.Count(c => c.Kind is ChannelKind.Mask or ChannelKind.Extra)),
            ("hasAlpha", doc.Channels.Any(c => c.Kind == ChannelKind.Alpha)),
            ("dpiX", Math.Round(dpiX, 3)),
            ("dpiY", Math.Round(dpiY, 3)),
            ("resolutionUnit", doc.Source.ResolutionUnit),
            ("widthMm", dpiX > 0 ? Math.Round(doc.Width / dpiX * 25.4, 2) : 0),
            ("heightMm", dpiY > 0 ? Math.Round(doc.Height / dpiY * 25.4, 2) : 0),
            ("compression", doc.Source.Compression),
            ("planar", doc.Source.Planar),
            ("tiled", doc.Source.Tiled),
            ("byteOrder", doc.Source.BigEndian ? "big-endian" : "little-endian"),
            ("pages", doc.Source.Pages),
            ("hasLayers", doc.Source.HasLayers),
            ("hasPaths", doc.PhotoshopResources.Any(r => PhotoshopResources.IsPath(r.Id))),
            ("hasIcc", doc.IccProfile != null),
            ("iccColorSpace", doc.IccProfile != null ? IccInfo.ColorSpace(doc.IccProfile) : ""),
            ("iccDescription", doc.IccProfile != null ? IccInfo.Description(doc.IccProfile) : ""),
        };
        var channels = doc.Channels.Select((c, i) => new ChannelRow(i, c.Kind.ToString().ToLowerInvariant(),
            c.Name ?? "", c.Color?.Describe(), c.Color?.Opacity)).ToList();

        return format switch
        {
            "json" => Json(props, channels),
            "xml" => Xml(props, channels),
            _ => Text(props, channels)
        };

        string Text(List<(string Key, object Value)> p, List<ChannelRow> ch)
        {
            var sb = new StringBuilder();
            foreach (var (k, v) in p) sb.AppendLine(inv, $"{k}: {Format(v)}");
            sb.AppendLine("channelList:");
            foreach (var c in ch)
            {
                sb.Append(inv, $"  {c.Index}: {c.Kind} \"{c.Name}\"");
                if (c.Color != null) sb.Append(inv, $" color={c.Color} solidity={c.Solidity}%");
                sb.AppendLine();
            }
            return sb.ToString();
        }
    }

    private static string Format(object v) => v switch
    {
        bool b => b ? "true" : "false",
        double d => d.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };

    private static string Json(List<(string Key, object Value)> props, List<ChannelRow> channels)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
               {
                   Indented = true,
                   Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
               }))
        {
            w.WriteStartObject();
            foreach (var (k, v) in props)
            {
                switch (v)
                {
                    case bool b: w.WriteBoolean(k, b); break;
                    case int i: w.WriteNumber(k, i); break;
                    case double d: w.WriteNumber(k, d); break;
                    default: w.WriteString(k, Format(v)); break;
                }
            }
            w.WriteStartArray("channelList");
            foreach (var c in channels)
            {
                w.WriteStartObject();
                w.WriteNumber("index", c.Index);
                w.WriteString("kind", c.Kind);
                w.WriteString("name", c.Name);
                if (c.Color != null)
                {
                    w.WriteString("color", c.Color);
                    w.WriteNumber("solidity", c.Solidity ?? 0);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()) + Environment.NewLine;
    }

    private static string Xml(List<(string Key, object Value)> props, List<ChannelRow> channels)
    {
        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(sb, new XmlWriterSettings { Indent = true, OmitXmlDeclaration = false }))
        {
            w.WriteStartElement("image");
            foreach (var (k, v) in props) w.WriteElementString(k, Format(v));
            w.WriteStartElement("channelList");
            foreach (var c in channels)
            {
                w.WriteStartElement("channel");
                w.WriteAttributeString("index", c.Index.ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("kind", c.Kind);
                w.WriteAttributeString("name", c.Name);
                if (c.Color != null)
                {
                    w.WriteAttributeString("color", c.Color);
                    w.WriteAttributeString("solidity", (c.Solidity ?? 0).ToString(CultureInfo.InvariantCulture));
                }
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
        }
        // StringBuilder output declares utf-16; Switch reads the text as UTF-8.
        return sb.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"") + Environment.NewLine;
    }
}
