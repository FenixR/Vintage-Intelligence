using System.Text.RegularExpressions;
using System.Xml;

namespace VSModToolkit.Core.ApiIndex;

public static partial class XmlDocReader
{
    public static Dictionary<string, string> LoadFromFile(string xmlPath)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(xmlPath))
        {
            return map;
        }

        try
        {
            using var stream = File.OpenRead(xmlPath);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreComments = true,
                IgnoreWhitespace = true
            };
            using var reader = XmlReader.Create(stream, settings);

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Name != "member")
                {
                    continue;
                }

                var name = reader.GetAttribute("name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                using var sub = reader.ReadSubtree();
                while (sub.Read())
                {
                    if (sub.NodeType == XmlNodeType.Element && sub.Name == "summary")
                    {
                        var text = NormalizeWhitespace(sub.ReadInnerXml());
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            map[name] = text;
                        }
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            // Skip malformed or unreadable XML doc sidecars gracefully
        }

        return map;
    }

    private static string NormalizeWhitespace(string xmlInner)
    {
        if (string.IsNullOrWhiteSpace(xmlInner))
        {
            return string.Empty;
        }

        // Convert <see cref="T:Foo.Bar"/> tags into readable Foo.Bar text, then strip remaining XML tags
        var withCrefs = CrefRegex().Replace(xmlInner, m =>
        {
            var val = m.Groups[1].Value;
            return val.Length > 2 && val[1] == ':' ? val[2..] : val;
        });
        var stripped = XmlTagRegex().Replace(withCrefs, " ");
        var decoded = System.Net.WebUtility.HtmlDecode(stripped);
        return MultiWhitespaceRegex().Replace(decoded, " ").Trim();
    }

    [GeneratedRegex(@"<see\s+cref=""([^""]+)""\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex CrefRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex XmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();
}
