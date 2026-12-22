using System.Buffers.Binary;

namespace MediaWizz;

/// <summary>
/// The two places where Explorer keeps the columns of the details view: a text
/// per folder type (the default for folders without a view of their own) and a
/// binary list per folder once it has been opened.
/// </summary>
public static class ExplorerColumns
{
    private const string Tags = "System.Keywords";
    private const int Header = 40, Entry = 24;
    private const uint Magic = 0xFDDFDFFD;

    /// <summary>System.Keywords as PROPERTYKEY.</summary>
    private static readonly byte[] Key =
        [0xE0, 0x85, 0x9F, 0xF2, 0xF9, 0x4F, 0x68, 0x10, 0xAB, 0x91, 0x08, 0x00, 0x2B, 0x27, 0xB3, 0xD9, 5, 0, 0, 0];

    /// <summary>
    /// "prop:0System.ItemNameDisplay;0System.Size;1System.Title": 0 is shown, 1 is
    /// offered in the menu; a width may follow in brackets. The tags go behind the last one shown.
    /// </summary>
    public static string AddTo(string list)
    {
        const string start = "prop:";
        if (!list.StartsWith(start, StringComparison.OrdinalIgnoreCase))
            return list;
        static string NameOf(string item)
        {
            var name = item.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            return name.StartsWith('(') && name.IndexOf(')') is > 0 and var close ? name[(close + 1)..] : name;
        }
        var items = list[start.Length..].Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (items.Any(i => i.StartsWith('0') && NameOf(i).Equals(Tags, StringComparison.OrdinalIgnoreCase)))
            return list;
        items.RemoveAll(i => NameOf(i).Equals(Tags, StringComparison.OrdinalIgnoreCase));
        items.Insert(items.FindLastIndex(i => i.StartsWith('0')) + 1, "0(30)" + Tags);
        return start + string.Join(';', items);
    }

    private static int Count(byte[] view)
    {
        if (view.Length < Header || BinaryPrimitives.ReadUInt32LittleEndian(view.AsSpan(16)) != Magic
            || BinaryPrimitives.ReadInt32LittleEndian(view.AsSpan(36)) != Entry)
            return -1;
        var count = BinaryPrimitives.ReadInt32LittleEndian(view.AsSpan(32));
        return count is >= 0 and < 1000 && view.Length == Header + count * Entry ? count : -1;
    }

    private static int Find(byte[] view, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (view.AsSpan(Header + i * Entry, Key.Length).SequenceEqual(Key))
                return i;
        }
        return -1;
    }

    /// <summary>The columns of a folder with the tags added at the end; null when they are there or the format is unknown.</summary>
    public static byte[]? AddTo(byte[] view, int width = 220)
    {
        var count = Count(view);
        if (count < 1 || Find(view, count) >= 0)
            return null;
        var result = new byte[view.Length + Entry];
        view.CopyTo(result, 0);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(32), count + 1);
        Key.CopyTo(result, view.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(view.Length + Key.Length), width);
        return result;
    }

    /// <summary>Takes the tags out again; null when there is nothing to take out.</summary>
    public static byte[]? RemoveFrom(byte[] view)
    {
        var count = Count(view);
        var index = count < 2 ? -1 : Find(view, count);
        if (index < 0)
            return null;
        var at = Header + index * Entry;
        byte[] result = [.. view[..at], .. view[(at + Entry)..]];
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(32), count - 1);
        return result;
    }

    /// <summary>Adds the tags to one of the lists for details pane, properties and tool tip.</summary>
    public static string AddToDetails(string list, bool full)
    {
        const string start = "prop:", group = "System.PropGroup.Description;";
        if (list.Contains(Tags, StringComparison.OrdinalIgnoreCase))
            return list;
        if (full && list.IndexOf(group, StringComparison.OrdinalIgnoreCase) is >= 0 and var at)
            return list.Insert(at + group.Length, Tags + ";");
        return list.StartsWith(start, StringComparison.OrdinalIgnoreCase) ? list.Insert(start.Length, Tags + ";") : $"{start}{Tags};{list}";
    }
}
