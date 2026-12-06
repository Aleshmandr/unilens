using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Unilens.Features.Navigation;

/// <summary>The XML documentation comment of a symbol as plain text: summary, parameters and return value.</summary>
public sealed record DocumentationText(string? Summary, IReadOnlyList<(string Name, string Text)> Parameters, string? Returns)
{
    private const int MaxLength = 600;

    /// <summary>Reads the documentation of a symbol; <c>null</c> when it has none or it is not valid XML.</summary>
    public static DocumentationText? From(ISymbol symbol, CancellationToken cancellationToken)
    {
        string? xml = symbol.GetDocumentationCommentXml(expandIncludes: false, cancellationToken: cancellationToken);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        if ((TryParse(xml) ?? TryParse($"<doc>{xml}</doc>")) is not { } root)
        {
            return null;
        }

        string? summary = Flatten(root.Element("summary"));
        List<(string Name, string Text)> parameters = [.. root.Elements("param")
            .Select(p => ((string?)p.Attribute("name") ?? "?", Flatten(p) ?? string.Empty))
            .Where(p => p.Item2.Length > 0)];
        string? returns = Flatten(root.Element("returns"));
        return summary is null && parameters.Count == 0 && returns is null ? null : new DocumentationText(summary, parameters, returns);
    }

    private static XElement? TryParse(string xml)
    {
        try
        {
            return XElement.Parse(xml);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The text of an element on one line: <c>&lt;see cref="T:Game.Player"/&gt;</c> becomes <c>Player</c>,
    /// <c>&lt;paramref name="x"/&gt;</c> becomes <c>x</c>, whitespace collapses.
    /// </summary>
    private static string? Flatten(XElement? element)
    {
        if (element is null)
        {
            return null;
        }

        StringBuilder builder = new();
        Append(builder, element);
        string text = string.Join(' ', builder.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > MaxLength)
        {
            text = text[..(MaxLength - 1)] + "…";
        }

        return text.Length == 0 ? null : text;
    }

    private static void Append(StringBuilder builder, XElement element)
    {
        foreach (XNode node in element.Nodes())
        {
            switch (node)
            {
                case XText text:
                    builder.Append(text.Value);
                    break;
                case XElement { Name.LocalName: "see" or "seealso" } reference:
                    string? target = (string?)reference.Attribute("cref") ?? (string?)reference.Attribute("langword") ?? (string?)reference.Attribute("href");
                    builder.Append(reference.Value.Length > 0 ? reference.Value : ShortCref(target));
                    break;
                case XElement { Name.LocalName: "paramref" or "typeparamref" } reference:
                    builder.Append((string?)reference.Attribute("name"));
                    break;
                case XElement { Name.LocalName: "para" or "br" } paragraph:
                    builder.Append(' ');
                    Append(builder, paragraph);
                    builder.Append(' ');
                    break;
                case XElement child:
                    Append(builder, child);
                    break;
            }
        }
    }

    /// <summary><c>M:Game.Player.TakeDamage(System.Int32)</c> → <c>Player.TakeDamage</c>.</summary>
    private static string ShortCref(string? cref)
    {
        if (string.IsNullOrEmpty(cref))
        {
            return string.Empty;
        }

        string name = cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
        int parenthesis = name.IndexOf('(', StringComparison.Ordinal);
        if (parenthesis >= 0)
        {
            name = name[..parenthesis];
        }

        string[] parts = name.Split('.');
        bool member = cref.Length > 2 && cref[1] == ':' && cref[0] is 'M' or 'P' or 'F' or 'E';
        return member && parts.Length >= 2 ? $"{parts[^2]}.{parts[^1]}" : parts[^1];
    }
}
