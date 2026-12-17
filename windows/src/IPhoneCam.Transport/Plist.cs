using System.Globalization;
using System.Text;
using System.Xml;

namespace IPhoneCam.Transport;

/// <summary>
/// Just enough XML property list for usbmux: write a flat dict of strings/integers/bools; read dict, array, string,
/// integer, real, true/false, data and date into Dictionary / List / string / long / double / bool / byte[] / string.
/// </summary>
public static class Plist
{
    public static byte[] WriteDict(IEnumerable<KeyValuePair<string, object>> items)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n<dict>\n");
        foreach (var (k, v) in items)
        {
            sb.Append("\t<key>").Append(Escape(k)).Append("</key>\n\t");
            switch (v)
            {
                case string s: sb.Append("<string>").Append(Escape(s)).Append("</string>"); break;
                case bool b: sb.Append(b ? "<true/>" : "<false/>"); break;
                case int or long or uint or ushort or short or byte:
                    sb.Append("<integer>").Append(Convert.ToString(v, CultureInfo.InvariantCulture)).Append("</integer>"); break;
                default: throw new ArgumentException($"unsupported plist value {v.GetType()}");
            }
            sb.Append('\n');
        }
        sb.Append("</dict>\n</plist>\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public static object? Parse(ReadOnlySpan<byte> xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true, IgnoreComments = true };
        using var r = XmlReader.Create(new MemoryStream(xml.ToArray()), settings);
        while (r.Read())
            if (r.NodeType == XmlNodeType.Element && r.Name == "plist")
            {
                r.Read();
                return ReadValue(r);
            }
        throw new FormatException("no <plist> element");
    }

    static object? ReadValue(XmlReader r)
    {
        if (r.NodeType != XmlNodeType.Element) throw new FormatException("expected a plist value");
        string name = r.Name;
        bool empty = r.IsEmptyElement;
        switch (name)
        {
            case "true": r.Read(); return true;
            case "false": r.Read(); return false;
            case "dict":
            {
                var d = new Dictionary<string, object?>();
                if (empty) { r.Read(); return d; }
                r.Read();
                while (r.NodeType != XmlNodeType.EndElement)
                {
                    if (r.Name != "key") throw new FormatException("dict entry without <key>");
                    var key = r.ReadElementContentAsString();
                    d[key] = ReadValue(r);
                }
                r.ReadEndElement();
                return d;
            }
            case "array":
            {
                var l = new List<object?>();
                if (empty) { r.Read(); return l; }
                r.Read();
                while (r.NodeType != XmlNodeType.EndElement) l.Add(ReadValue(r));
                r.ReadEndElement();
                return l;
            }
        }
        var text = r.ReadElementContentAsString();
        return name switch
        {
            "string" or "date" => text,
            "integer" => long.Parse(text, CultureInfo.InvariantCulture),
            "real" => double.Parse(text, CultureInfo.InvariantCulture),
            "data" => Convert.FromBase64String(text.Trim()),
            _ => throw new FormatException($"unsupported plist element <{name}>"),
        };
    }
}
