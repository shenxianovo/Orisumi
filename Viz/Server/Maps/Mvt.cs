using System.Buffers.Binary;
using System.Text;

namespace Orisumi.Viz;

internal static class Mvt
{
    internal sealed class Feature(string layer, int extent)
    {
        internal string Layer => layer;
        internal int Extent => extent;
        internal int Type, Rank;
        internal string? Kind, Detail, Name, Chinese;
        internal double? Height;
        internal List<List<(int X, int Y)>> Paths = [];
    }

    private ref struct Fields(ReadOnlySpan<byte> source)
    {
        private ReadOnlySpan<byte> rest = source;
        internal ReadOnlySpan<byte> Data;
        internal long Value;

        internal int Next()
        {
            if (rest.IsEmpty) return 0;
            int tag = (int)Varint.Read(ref rest);
            int size = (tag & 7) switch
            {
                0 => 0,
                1 => 8,
                2 => (int)Varint.Read(ref rest),
                5 => 4,
                _ => throw new InvalidDataException("矢量瓦片字段无效。")
            };
            if ((tag & 7) == 0) Value = Varint.Read(ref rest);
            Data = rest[..size];
            rest = rest[size..];
            return tag >> 3;
        }
    }

    private static object Value(ReadOnlySpan<byte> bytes)
    {
        var f = new Fields(bytes);
        return f.Next() switch
        {
            1 => Encoding.UTF8.GetString(f.Data),
            2 => (double)BinaryPrimitives.ReadSingleLittleEndian(f.Data),
            3 => BinaryPrimitives.ReadDoubleLittleEndian(f.Data),
            6 => (double)Signed(f.Value),
            _ => (double)f.Value
        };
    }

    internal static void Read(ReadOnlySpan<byte> bytes, bool buildings, Action<Feature> visit)
    {
        var tile = new Fields(bytes);
        for (int tag; (tag = tile.Next()) != 0;)
        {
            if (tag != 3) continue;
            var layer = new Fields(tile.Data);
            string? name = null;
            int extent = 4096;
            var keys = new List<string>();
            var values = new List<object>();
            for (int field; (field = layer.Next()) != 0;)
            {
                if (field == 1)
                {
                    name = Encoding.UTF8.GetString(layer.Data);
                    if (buildings ? name != "buildings" : name is not ("water" or "roads" or "places"))
                    {
                        name = null;
                        break;
                    }
                }
                if (field == 3) keys.Add(Encoding.UTF8.GetString(layer.Data));
                if (field == 4) values.Add(Value(layer.Data));
                if (field == 5) extent = (int)layer.Value;
            }
            if (name == null) continue;
            layer = new Fields(tile.Data);
            for (int field; (field = layer.Next()) != 0;)
            {
                if (field != 2) continue;
                var feature = new Feature(name, extent);
                var f = new Fields(layer.Data);
                for (int id; (id = f.Next()) != 0;)
                {
                    if (id == 3) feature.Type = (int)f.Value;
                    if (id == 4) Geometry(f.Data, feature);
                    if (id != 2) continue;
                    var tags = f.Data;
                    while (!tags.IsEmpty)
                    {
                        string key = keys[(int)Varint.Read(ref tags)];
                        object value = values[(int)Varint.Read(ref tags)];
                        switch (key)
                        {
                            case "kind": feature.Kind = value as string; break;
                            case "kind_detail": feature.Detail = value as string; break;
                            case "name": feature.Name = value as string; break;
                            case "name:zh-Hans": feature.Chinese = value as string; break;
                            case "population_rank": feature.Rank = (int)(double)value; break;
                            case "height": feature.Height = value as double?; break;
                        }
                    }
                }
                visit(feature);
            }
        }
    }

    private static int Signed(long n) => (int)((n >> 1) ^ -(n & 1));

    private static void Geometry(ReadOnlySpan<byte> bytes, Feature feature)
    {
        int x = 0, y = 0;
        while (!bytes.IsEmpty)
        {
            int command = (int)Varint.Read(ref bytes);
            for (int i = 0; i < command >> 3; i++)
            {
                switch (command & 7)
                {
                    case 1:
                        feature.Paths.Add([]);
                        goto case 2;
                    case 2:
                        x += Signed(Varint.Read(ref bytes));
                        y += Signed(Varint.Read(ref bytes));
                        feature.Paths[^1].Add((x, y));
                        break;
                    case 7:
                        feature.Paths[^1].Add(feature.Paths[^1][0]);
                        break;
                    default: throw new InvalidDataException("矢量瓦片几何指令无效。");
                }
            }
        }
    }
}
