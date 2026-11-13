using System.Text;

namespace PluginTools;

/// <summary>Reads only a plugin's TES4 header: flags and master list. Used to find dependents
/// without parsing whole plugins.</summary>
public static class PluginHeader
{
    public static bool IsPluginFile(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".esp", StringComparison.OrdinalIgnoreCase) || ext.Equals(".esm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".esl", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> Masters(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        if (fs.Length < 24 || Encoding.ASCII.GetString(br.ReadBytes(4)) != "TES4")
            throw new InvalidDataException($"{path} is not a Fallout 4 plugin");
        var size = br.ReadUInt32();
        fs.Position = 24;
        var data = br.ReadBytes((int)size);
        var masters = new List<string>();
        for (var pos = 0; pos + 6 <= data.Length;)
        {
            var type = Encoding.ASCII.GetString(data, pos, 4);
            var len = BitConverter.ToUInt16(data, pos + 4);
            if (type == "MAST")
                masters.Add(Encoding.Latin1.GetString(data, pos + 6, len).TrimEnd('\0'));
            pos += 6 + len;
        }
        return masters;
    }
}
