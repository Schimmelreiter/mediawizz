using System.Text;
using System.Xml;

namespace MediaWizz;

/// <summary>
/// Tags in the .nfo of a movie, as Kodi, Jellyfin, Emby and Plex read them:
/// genres as &lt;genre&gt;, everything else as &lt;tag&gt;. Entries from elsewhere, e.g. from
/// a scraper, stay; an .nfo that is not XML of a known kind is left alone.
/// </summary>
public static class NfoFile
{
    private static readonly string[] Roots = ["movie", "episodedetails", "tvshow", "musicvideo"];

    public static bool IsReadable(byte[] raw) => Load(raw) is not null;

    private static XmlDocument? Load(byte[] raw)
    {
        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(raw), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document.Load(reader);
        }
        catch (Exception e) when (e is XmlException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        return document.DocumentElement is { } root && Roots.Contains(root.Name) ? document : null;
    }

    /// <summary>Adds what is new and removes what was there before and is gone now. Null: nothing to change, or not ours to touch.</summary>
    public static byte[]? Update(byte[] raw, IReadOnlyCollection<(string Name, bool Genre)> before, IReadOnlyCollection<(string Name, bool Genre)> now)
    {
        if (Load(raw) is not { DocumentElement: { } root } document)
            return null;

        var changed = false;
        foreach (var genre in new[] { true, false })
        {
            var element = genre ? "genre" : "tag";
            var wanted = now.Where(t => t.Genre == genre).Select(t => t.Name).ToList();
            var present = root.ChildNodes.OfType<XmlElement>().Where(e => e.Name == element).ToList();
            foreach (var old in present.Where(e => before.Any(t => t.Genre == genre && Tag.Same(t.Name, e.InnerText.Trim()))
                         && !wanted.Contains(e.InnerText.Trim(), StringComparer.OrdinalIgnoreCase)).ToList())
            {
                if (old.PreviousSibling is XmlWhitespace or XmlSignificantWhitespace)
                    root.RemoveChild(old.PreviousSibling);
                root.RemoveChild(old);
                present.Remove(old);
                changed = true;
            }
            foreach (var name in wanted.Where(n => !present.Any(e => Tag.Same(e.InnerText.Trim(), n))))
            {
                var fresh = document.CreateElement(element);
                fresh.InnerText = name;
                XmlNode? after = present.LastOrDefault()
                    ?? root.ChildNodes.OfType<XmlElement>().LastOrDefault(e => e.Name is "genre" or "tag")
                    ?? root.ChildNodes.OfType<XmlElement>().LastOrDefault();
                var indent = root.FirstChild is XmlWhitespace or XmlSignificantWhitespace ? root.FirstChild.Value! : "\n  ";
                if (after is null)
                    root.PrependChild(fresh);
                else
                    root.InsertAfter(fresh, after);
                root.InsertBefore(document.CreateWhitespace(indent), fresh);
                present.Add(fresh);
                changed = true;
            }
        }
        if (!changed)
            return null;
        if (root.LastChild is XmlElement)
            root.AppendChild(document.CreateWhitespace("\n"));
        var bom = raw.AsSpan().StartsWith((byte[])[0xEF, 0xBB, 0xBF]);
        using var output = new MemoryStream();
        var declared = (document.FirstChild as XmlDeclaration)?.Encoding;
        Encoding encoding;
        try
        {
            encoding = string.IsNullOrEmpty(declared) || declared.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                ? new UTF8Encoding(bom) : Encoding.GetEncoding(declared);
        }
        catch (ArgumentException)
        {
            return null;
        }
        using (var writer = new StreamWriter(output, encoding))
        {
            // Reading turns every line end into a bare \n.
            var text = document.OuterXml;
            writer.Write(raw.AsSpan().IndexOf("\r\n"u8) >= 0 ? text.Replace("\n", "\r\n") : text);
        }
        return output.ToArray();
    }

    /// <summary>
    /// A file with nothing but what <see cref="Create"/> writes, made anew: tags in
    /// alphabetical order, those from elsewhere included. Null when there is more in it.
    /// </summary>
    public static byte[]? Renew(byte[] raw, IReadOnlyCollection<(string Name, bool Genre)> before, IReadOnlyCollection<(string Name, bool Genre)> now)
    {
        if (Load(raw)?.DocumentElement is not { Name: "movie" } root
            || root.ChildNodes.Cast<XmlNode>().Any(n => n is not (XmlWhitespace or XmlSignificantWhitespace) && n.Name is not ("title" or "year" or "genre" or "tag")))
            return null;
        string? Of(string name) => root.ChildNodes.OfType<XmlElement>().FirstOrDefault(e => e.Name == name)?.InnerText.Trim();
        if (Of("title") is not { Length: > 0 } title)
            return null;
        var tags = root.ChildNodes.OfType<XmlElement>().Where(e => e.Name is "genre" or "tag").Select(e => (Name: e.InnerText.Trim(), Genre: e.Name == "genre"))
            .Where(t => !before.Any(b => b.Genre == t.Genre && Tag.Same(b.Name, t.Name))).Concat(now)
            .DistinctBy(t => (t.Name.ToUpperInvariant(), t.Genre)).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return Create(title, int.TryParse(Of("year"), out var year) ? year : null, tags);
    }

    public static byte[] Create(string title, int? year, IReadOnlyCollection<(string Name, bool Genre)> tags)
    {
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true, NewLineChars = "\r\n" };
        using var output = new MemoryStream();
        using (var x = XmlWriter.Create(output, settings))
        {
            x.WriteStartDocument(true);
            x.WriteStartElement("movie");
            x.WriteElementString("title", title);
            if (year is { } y)
                x.WriteElementString("year", y.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var (name, genre) in tags.OrderByDescending(t => t.Genre))
                x.WriteElementString(genre ? "genre" : "tag", name);
            x.WriteEndElement();
        }
        return output.ToArray();
    }
}
