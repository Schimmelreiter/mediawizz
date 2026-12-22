using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static MediaWizz.Windows.Native;

namespace MediaWizz.Windows;

/// <summary>
/// Reads a volume's NTFS change journal. Entries are folded per file: only
/// the final state when the file is closed counts, so writing a large file
/// gives one "created", not thousands of "extended".
/// </summary>
internal static class UsnJournal
{
    private const int BufferSize = 256 * 1024;
    private const int MaxRecordsPerCall = 200_000;

    private const uint DataReasons = USN_REASON_DATA_OVERWRITE | USN_REASON_DATA_EXTEND
                                     | USN_REASON_DATA_TRUNCATION | USN_REASON_BASIC_INFO_CHANGE;

    /// <summary>The content was written, not only dates or attributes.</summary>
    private const uint ContentReasons = USN_REASON_DATA_OVERWRITE | USN_REASON_DATA_EXTEND | USN_REASON_DATA_TRUNCATION;

    /// <summary>A named stream was added, written or removed. Tags live in one.</summary>
    private const uint StreamReasons = USN_REASON_NAMED_DATA_OVERWRITE | USN_REASON_NAMED_DATA_EXTEND
                                       | USN_REASON_NAMED_DATA_TRUNCATION | USN_REASON_STREAM_CHANGE;

    public static JournalBatch Read(VolumeInfo volume, long? journalId, long? nextUsn)
    {
        using var handle = CreateFileW(volume.Guid.TrimEnd('\\'), GENERIC_READ, FILE_SHARE_ALL, IntPtr.Zero,
            OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"open {volume.Mount}");

        var data = Query(handle);
        var current = (long)data.UsnJournalID;
        if (journalId is null || nextUsn is null)
            return new JournalBatch(current, data.NextUsn, [], false);
        if (journalId != current || nextUsn < data.FirstUsn || nextUsn > data.NextUsn)
            return new JournalBatch(current, data.NextUsn, [], true);

        var changes = new List<Change>();
        var pending = new Dictionary<long, (uint Reasons, string? OldPath)>();
        var paths = new PathCache(handle, volume);
        var position = nextUsn.Value;
        var records = 0;
        var buffer = Marshal.AllocHGlobal(BufferSize);
        var input = Marshal.AllocHGlobal(Marshal.SizeOf<READ_USN_JOURNAL_DATA_V0>());
        try
        {
            while (records < MaxRecordsPerCall)
            {
                Marshal.StructureToPtr(new READ_USN_JOURNAL_DATA_V0
                {
                    StartUsn = position,
                    ReasonMask = 0xFFFFFFFF,
                    UsnJournalID = data.UsnJournalID,
                }, input, false);
                if (!DeviceIoControl(handle, FSCTL_READ_USN_JOURNAL, input, Marshal.SizeOf<READ_USN_JOURNAL_DATA_V0>(),
                        buffer, BufferSize, out var returned, IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error is ERROR_JOURNAL_ENTRY_DELETED or ERROR_JOURNAL_NOT_ACTIVE or ERROR_JOURNAL_DELETE_IN_PROGRESS)
                        return new JournalBatch(current, Query(handle).NextUsn, [], true);
                    if (error == ERROR_HANDLE_EOF)
                        break;
                    // The stored position is not the start of an entry: the volume was set back to an
                    // earlier state (a shadow copy, an image) and its journal has grown past it since.
                    if (error == ERROR_INVALID_PARAMETER && position == nextUsn.Value)
                        return new JournalBatch(current, Query(handle).NextUsn, [], true);
                    throw new Win32Exception(error, $"read journal of {volume.Mount}");
                }
                var next = Marshal.ReadInt64(buffer);
                if (returned <= 8)
                {
                    position = next;
                    break;
                }
                var offset = 8;
                while (offset < returned)
                {
                    var record = Parse(buffer + offset);
                    offset += record.Length;
                    records++;
                    Fold(record, pending, paths, changes);
                }
                if (next == position)
                    break;
                position = next;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(input);
        }
        return new JournalBatch(current, position, changes, false);
    }

    /// <summary>
    /// Whether the content of a file was written from a position of the journal up
    /// to now. Every entry counts, also that of a file still open: the journal
    /// notes a write when it begins. True when the journal cannot tell.
    /// </summary>
    public static bool ContentWrittenSince(VolumeInfo volume, long journalId, long usn, long fileReference)
    {
        using var handle = CreateFileW(volume.Guid.TrimEnd('\\'), GENERIC_READ, FILE_SHARE_ALL, IntPtr.Zero,
            OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return true;
        var data = Query(handle);
        if ((long)data.UsnJournalID != journalId || usn < data.FirstUsn || usn > data.NextUsn)
            return true;
        const uint written = ContentReasons | USN_REASON_FILE_CREATE | USN_REASON_FILE_DELETE;
        var position = usn;
        var buffer = Marshal.AllocHGlobal(BufferSize);
        var input = Marshal.AllocHGlobal(Marshal.SizeOf<READ_USN_JOURNAL_DATA_V0>());
        try
        {
            for (var records = 0; records < MaxRecordsPerCall;)
            {
                Marshal.StructureToPtr(new READ_USN_JOURNAL_DATA_V0
                {
                    StartUsn = position,
                    ReasonMask = 0xFFFFFFFF,
                    UsnJournalID = data.UsnJournalID,
                }, input, false);
                if (!DeviceIoControl(handle, FSCTL_READ_USN_JOURNAL, input, Marshal.SizeOf<READ_USN_JOURNAL_DATA_V0>(),
                        buffer, BufferSize, out var returned, IntPtr.Zero))
                    return Marshal.GetLastWin32Error() != ERROR_HANDLE_EOF;
                var next = Marshal.ReadInt64(buffer);
                for (var offset = 8; offset < returned; records++)
                {
                    var record = Parse(buffer + offset);
                    offset += record.Length;
                    if (record.File == fileReference && (record.Reason & written) != 0)
                        return true;
                }
                if (returned <= 8 || next == position)
                    return false;
                position = next;
            }
            return true; // more happened than is worth reading: not sure, so nothing is concluded
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(input);
        }
    }

    /// <summary>Current journal; creates one (64 MB) if the volume has none.</summary>
    private static USN_JOURNAL_DATA_V0 Query(SafeFileHandle handle)
    {
        var size = Marshal.SizeOf<USN_JOURNAL_DATA_V0>();
        var output = Marshal.AllocHGlobal(size);
        try
        {
            if (DeviceIoControl(handle, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, output, size, out _, IntPtr.Zero))
                return Marshal.PtrToStructure<USN_JOURNAL_DATA_V0>(output);
            var error = Marshal.GetLastWin32Error();
            if (error != ERROR_JOURNAL_NOT_ACTIVE)
                throw new Win32Exception(error, "query journal");

            var create = Marshal.AllocHGlobal(Marshal.SizeOf<CREATE_USN_JOURNAL_DATA>());
            try
            {
                Marshal.StructureToPtr(new CREATE_USN_JOURNAL_DATA { MaximumSize = 64UL << 20, AllocationDelta = 8UL << 20 }, create, false);
                if (!DeviceIoControl(handle, FSCTL_CREATE_USN_JOURNAL, create, Marshal.SizeOf<CREATE_USN_JOURNAL_DATA>(), IntPtr.Zero, 0, out _, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "create journal");
            }
            finally
            {
                Marshal.FreeHGlobal(create);
            }
            if (!DeviceIoControl(handle, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, output, size, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "query journal");
            return Marshal.PtrToStructure<USN_JOURNAL_DATA_V0>(output);
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    internal readonly record struct Record(int Length, long File, long Parent, uint Reason, bool Directory, string Name, long Usn = 0);

    /// <summary>Reads a USN_RECORD_V2 or V3 (V3 has 128-bit IDs; NTFS uses the low 64 bits).</summary>
    private static Record Parse(IntPtr p)
    {
        var length = Marshal.ReadInt32(p);
        var major = Marshal.ReadInt16(p, 4);
        long file, parent;
        int rest;
        if (major >= 3)
        {
            file = Marshal.ReadInt64(p, 8);
            parent = Marshal.ReadInt64(p, 24);
            rest = 40;
        }
        else
        {
            file = Marshal.ReadInt64(p, 8);
            parent = Marshal.ReadInt64(p, 16);
            rest = 24;
        }
        // Usn (8), TimeStamp (8), Reason (4), SourceInfo (4), SecurityId (4), FileAttributes (4), NameLength (2), NameOffset (2)
        var reason = (uint)Marshal.ReadInt32(p, rest + 16);
        var attributes = (uint)Marshal.ReadInt32(p, rest + 28);
        var nameLength = Marshal.ReadInt16(p, rest + 32);
        var nameOffset = Marshal.ReadInt16(p, rest + 34);
        var name = Marshal.PtrToStringUni(p + nameOffset, nameLength / 2) ?? "";
        return new Record(length, file, parent, reason, (attributes & 0x10) != 0, name, Marshal.ReadInt64(p, rest));
    }

    private static void Fold(Record r, Dictionary<long, (uint Reasons, string? OldPath)> pending, PathCache paths,
        List<Change> changes)
    {
        var (reasons, oldPath) = pending.GetValueOrDefault(r.File);
        reasons |= r.Reason;
        if ((r.Reason & USN_REASON_RENAME_OLD_NAME) != 0)
        {
            oldPath = paths.Child(r.Parent, r.Name);
            if (r.Directory)
                paths.Forget(); // every path below the renamed folder
        }
        if ((r.Reason & USN_REASON_CLOSE) == 0)
        {
            pending[r.File] = (reasons, oldPath);
            return;
        }
        pending.Remove(r.File);

        var created = (reasons & USN_REASON_FILE_CREATE) != 0;
        var deleted = (reasons & USN_REASON_FILE_DELETE) != 0;
        var streams = (reasons & StreamReasons) != 0;
        var data = (reasons & ContentReasons) != 0;
        if (created && deleted)
            return; // a temporary file

        var path = paths.Child(r.Parent, r.Name);
        // The folder may be gone as well (a deleted folder): the file ID still tells which file it was.
        if (deleted)
            changes.Add(new Change(ChangeKind.Deleted, path, null, r.File, r.Directory));
        else if (path is null)
            return; // deleted later; that entry follows
        else if ((reasons & USN_REASON_RENAME_NEW_NAME) != 0 && !created)
            changes.Add(new Change(ChangeKind.Renamed, path, oldPath, r.File, r.Directory, streams, data, r.Usn));
        else if (created)
            changes.Add(new Change(ChangeKind.Created, path, null, r.File, r.Directory));
        else if ((reasons & (DataReasons | StreamReasons | USN_REASON_HARD_LINK_CHANGE)) != 0)
            changes.Add(new Change(ChangeKind.Modified, path, null, r.File, r.Directory, streams, data, r.Usn));
    }

    /// <summary>Folder paths by file ID, looked up through the volume.</summary>
    private sealed class PathCache(SafeFileHandle volume, VolumeInfo info)
    {
        private readonly Dictionary<long, string?> _folders = [];

        public void Forget() => _folders.Clear();

        public string? Child(long parent, string name)
        {
            if (!_folders.TryGetValue(parent, out var folder))
            {
                folder = Resolve(parent);
                _folders[parent] = folder;
            }
            return folder is null ? null : Path.Combine(folder, name);
        }

        private string? Resolve(long id)
        {
            var descriptor = new FILE_ID_DESCRIPTOR
            {
                dwSize = (uint)Marshal.SizeOf<FILE_ID_DESCRIPTOR>(),
                Type = 0,
                FileId = id,
            };
            using var handle = OpenFileById(volume, ref descriptor, FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, FILE_FLAG_BACKUP_SEMANTICS);
            return handle.IsInvalid ? null : RealPath(handle, _ => info.Mount);
        }
    }
}
