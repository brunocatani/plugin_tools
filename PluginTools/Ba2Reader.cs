using System.IO.Compression;
using System.Text;

namespace PluginTools;

/// <summary>Minimal reader for Fallout 4 general (GNRL) BA2 archives: file names and file data.
/// Texture (DX10) archives hold no scripts or configs, so only their names are listed.</summary>
public sealed class Ba2Reader : IDisposable
{
    private readonly FileStream _fs;
    private readonly List<(string Name, ulong Offset, uint Packed, uint Size)> _files = new();

    public bool IsGeneral { get; }
    public IEnumerable<string> Names => _files.Select(f => f.Name);

    public Ba2Reader(string path)
    {
        _fs = File.OpenRead(path);
        var br = new BinaryReader(_fs);
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "BTDX")
            throw new InvalidDataException($"{path} is not a BA2 archive");
        br.ReadUInt32(); // version: 1, 7 and 8 share this layout
        var type = Encoding.ASCII.GetString(br.ReadBytes(4));
        var count = br.ReadUInt32();
        var nameTable = br.ReadUInt64();
        IsGeneral = type == "GNRL";
        var entries = new List<(ulong, uint, uint)>();
        if (IsGeneral)
        {
            for (var i = 0; i < count; i++)
            {
                br.ReadBytes(16); // name hash, extension, directory hash, flags
                var offset = br.ReadUInt64();
                var packed = br.ReadUInt32();
                var size = br.ReadUInt32();
                br.ReadUInt32(); // alignment marker
                entries.Add((offset, packed, size));
            }
        }
        _fs.Position = (long)nameTable;
        for (var i = 0; i < count; i++)
        {
            var len = br.ReadUInt16();
            var name = Encoding.Latin1.GetString(br.ReadBytes(len)).Replace('/', '\\');
            var (o, p, s) = IsGeneral ? entries[i] : (0UL, 0U, 0U);
            _files.Add((name, o, p, s));
        }
    }

    public byte[] Read(string name)
    {
        var f = _files.First(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        _fs.Position = (long)f.Offset;
        if (f.Packed == 0)
        {
            var raw = new byte[f.Size];
            _fs.ReadExactly(raw);
            return raw;
        }
        var packed = new byte[f.Packed];
        _fs.ReadExactly(packed);
        using var z = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
        var output = new byte[f.Size];
        z.ReadExactly(output);
        return output;
    }

    public void Dispose() => _fs.Dispose();
}
