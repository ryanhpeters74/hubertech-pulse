using System.Xml;
using System.Xml.Linq;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public sealed class OpmlParseException(string message) : Exception(message);

public sealed record OpmlOutline(string? Title, string? XmlUrl, string? HtmlUrl);

/// <summary>OPML subscription lists. DTDs are prohibited and no external resource is ever resolved.</summary>
public static class OpmlParser
{
    public const int MaxOutlines = 500;

    public static IReadOnlyList<OpmlOutline> Parse(byte[] xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
        };

        XDocument document;
        try
        {
            using var stream = new MemoryStream(xml);
            using var reader = XmlReader.Create(stream, settings);
            document = XDocument.Load(reader);
        }
        catch (XmlException ex) when (ex.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase))
        {
            throw new OpmlParseException("OPML rejected: DTDs are not allowed.");
        }
        catch (XmlException ex)
        {
            throw new OpmlParseException($"OPML is not valid XML: {ex.Message}");
        }

        if (document.Root is not { } root || !root.Name.LocalName.Equals("opml", StringComparison.OrdinalIgnoreCase))
        {
            throw new OpmlParseException("Not an OPML document: expected an <opml> root element.");
        }

        return root.Descendants()
            .Where(e => e.Name.LocalName == "outline")
            .Select(e => new OpmlOutline(
                Attr(e, "text") ?? Attr(e, "title"),
                Attr(e, "xmlUrl"),
                Attr(e, "htmlUrl")))
            .Where(o => o.XmlUrl is not null || o.HtmlUrl is not null)
            .Take(MaxOutlines)
            .ToList();
    }

    private static string? Attr(XElement element, string name)
    {
        var value = element.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
