using System.Globalization;
using System.Text;
using System.Xml;

namespace IPhoneFotos.Apple;

/// <summary>Plist XML mínimo: dict, array, string, integer, real, bool, data, date.</summary>
public static class Plist
{
    public static byte[] Write(Dictionary<string, object> root)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n");
        WriteValue(sb, root);
        sb.Append("</plist>\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    static void WriteValue(StringBuilder sb, object v)
    {
        switch (v)
        {
            case Dictionary<string, object> d:
                sb.Append("<dict>");
                foreach (var (k, x) in d) { sb.Append("<key>").Append(Esc(k)).Append("</key>"); WriteValue(sb, x); }
                sb.Append("</dict>");
                break;
            case IEnumerable<object> a:
                sb.Append("<array>");
                foreach (var x in a) WriteValue(sb, x);
                sb.Append("</array>");
                break;
            case string s: sb.Append("<string>").Append(Esc(s)).Append("</string>"); break;
            case bool b: sb.Append(b ? "<true/>" : "<false/>"); break;
            case byte[] bytes: sb.Append("<data>").Append(Convert.ToBase64String(bytes)).Append("</data>"); break;
            case int or long or uint or ulong: sb.Append("<integer>").Append(Convert.ToString(v, CultureInfo.InvariantCulture)).Append("</integer>"); break;
            case double dd: sb.Append("<real>").Append(dd.ToString("R", CultureInfo.InvariantCulture)).Append("</real>"); break;
            default: throw new NotSupportedException(v.GetType().Name);
        }
    }

    static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public static Dictionary<string, object> Read(byte[] xml)
    {
        var doc = new XmlDocument { XmlResolver = null };
        using var r = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        doc.Load(r);
        var plist = doc.DocumentElement ?? throw new InvalidDataException("plist vacío");
        var first = plist.ChildNodes.OfType<XmlElement>().FirstOrDefault() ?? throw new InvalidDataException("plist vacío");
        return ReadValue(first) as Dictionary<string, object> ?? throw new InvalidDataException("plist sin dict");
    }

    static object ReadValue(XmlElement e)
    {
        switch (e.Name)
        {
            case "dict":
                var d = new Dictionary<string, object>();
                string? key = null;
                foreach (var c in e.ChildNodes.OfType<XmlElement>())
                {
                    if (c.Name == "key") key = c.InnerText;
                    else if (key != null) { d[key] = ReadValue(c); key = null; }
                }
                return d;
            case "array": return e.ChildNodes.OfType<XmlElement>().Select(ReadValue).ToList();
            case "string": return e.InnerText;
            case "integer": return long.Parse(e.InnerText.Trim(), CultureInfo.InvariantCulture);
            case "real": return double.Parse(e.InnerText.Trim(), CultureInfo.InvariantCulture);
            case "true": return true;
            case "false": return false;
            case "data": return Convert.FromBase64String(new string(e.InnerText.Where(ch => !char.IsWhiteSpace(ch)).ToArray()));
            case "date": return DateTime.Parse(e.InnerText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            default: return e.InnerText;
        }
    }
}
