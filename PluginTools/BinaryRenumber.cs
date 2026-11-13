using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace PluginTools;

/// <summary>
/// Byte-level second half of compaction. Mutagen's RemapLinks rewrites every reference field it knows;
/// this pass renumbers what is not a reference field: the form ID in each record header and the
/// parent form ID in group labels (world, cell and topic children). It then scans every record's data
/// for a leftover old form ID, which would be a reference in a field Mutagen does not define.
/// </summary>
public static class BinaryRenumber
{
    // group types whose label is the form ID of the parent record
    private static readonly HashSet<int> ParentLabelGroups = new() { 1, 6, 7, 8, 9, 10 };

    /// <param name="targetIndex">master index of the compacted plugin as seen from this file
    /// (its own master count when the file is the compacted plugin itself)</param>
    /// <returns>Leftover old form IDs found in record data, as readable lines.</returns>
    public static List<string> Apply(string path, int targetIndex, IReadOnlyDictionary<uint, uint> mapping, bool setLightFlag)
    {
        var data = File.ReadAllBytes(path);
        var span = data.AsSpan();
        var headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);
        if (setLightFlag)
        {
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(span[8..]);
            BinaryPrimitives.WriteUInt32LittleEndian(span[8..], flags | 0x200);
            SetNextObjectId(span.Slice(24, headerSize), mapping.Values.Max() + 1);
        }

        var prefix = (uint)targetIndex << 24;
        var leftovers = new List<string>();
        var oldIds = mapping.Keys.Select(k => prefix | k).ToHashSet();
        Walk(data, 24 + headerSize, data.Length);
        File.WriteAllBytes(path, data);
        return leftovers;

        void Walk(byte[] d, int pos, int end)
        {
            while (pos + 24 <= end)
            {
                var type = Encoding.ASCII.GetString(d, pos, 4);
                var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 4));
                if (type == "GRUP")
                {
                    var groupType = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(pos + 12));
                    if (ParentLabelGroups.Contains(groupType))
                        Remap(d, pos + 8);
                    Walk(d, pos + 24, pos + size);
                    pos += size;
                    continue;
                }
                var recordFlags = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 8));
                Remap(d, pos + 12);
                var body = d.AsSpan(pos + 24, size).ToArray();
                if ((recordFlags & 0x40000) != 0)
                {
                    using var z = new ZLibStream(new MemoryStream(body, 4, body.Length - 4), CompressionMode.Decompress);
                    using var ms = new MemoryStream();
                    z.CopyTo(ms);
                    body = ms.ToArray();
                }
                for (var i = 0; i + 4 <= body.Length; i++)
                    if (oldIds.Contains(BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i))))
                    {
                        var id = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 12));
                        leftovers.Add($"{type} {id:X8} at data offset {i}: old ID {BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i)):X8}");
                    }
                pos += 24 + size;
            }
        }

        void Remap(byte[] d, int at)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(at));
            if ((id & 0xFF000000) == prefix && mapping.TryGetValue(id & 0xFFFFFF, out var to))
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(at), prefix | to);
        }
    }

    public static void SetLightFlag(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        Span<byte> head = stackalloc byte[12];
        fs.ReadExactly(head);
        if (Encoding.ASCII.GetString(head[..4]) != "TES4")
            throw new InvalidDataException($"{path} is not a plugin");
        BinaryPrimitives.WriteUInt32LittleEndian(head[8..], BinaryPrimitives.ReadUInt32LittleEndian(head[8..]) | 0x200);
        fs.Position = 8;
        fs.Write(head[8..12]);
    }

    // HEDR: float version, int32 record count, uint32 next object ID
    private static void SetNextObjectId(Span<byte> header, uint next)
    {
        for (var pos = 0; pos + 6 <= header.Length;)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(header[(pos + 4)..]);
            if (Encoding.ASCII.GetString(header.Slice(pos, 4)) == "HEDR" && len >= 12)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(header[(pos + 14)..], next);
                return;
            }
            pos += 6 + len;
        }
    }
}
