using System.Buffers.Binary;
using System.IO.Compression;

namespace Orisumi.Viz;

internal static class Terrarium
{
    internal static float[] Decode(ReadOnlySpan<byte> png)
    {
        using var data = new MemoryStream();
        int width = 0, height = 0, channels = 0;
        png = png[8..];
        while (!png.IsEmpty)
        {
            int size = BinaryPrimitives.ReadInt32BigEndian(png);
            var type = png[4..8];
            var bytes = png.Slice(8, size);
            if (type.SequenceEqual("IHDR"u8))
            {
                width = BinaryPrimitives.ReadInt32BigEndian(bytes);
                height = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]);
                if (bytes[8] != 8 || bytes[9] is not (2 or 6) || bytes[12] != 0)
                    throw new InvalidDataException("高程瓦片格式不符。");
                channels = bytes[9] == 2 ? 3 : 4;
            }
            if (type.SequenceEqual("IDAT"u8)) data.Write(bytes);
            png = png[(size + 12)..];
        }
        data.Position = 0;
        using var zlib = new ZLibStream(data, CompressionMode.Decompress);
        var result = new float[width * height];
        var previous = new byte[width * channels];
        var row = new byte[previous.Length];
        for (int y = 0; y < height; y++)
        {
            int filter = zlib.ReadByte();
            zlib.ReadExactly(row);
            for (int i = 0; i < row.Length; i++)
            {
                int a = i < channels ? 0 : row[i - channels], b = previous[i], c = i < channels ? 0 : previous[i - channels];
                row[i] += (byte)(filter switch
                {
                    0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c),
                    _ => throw new InvalidDataException("高程瓦片滤波无效。")
                });
            }
            for (int x = 0; x < width; x++)
            {
                int i = x * channels;
                result[y * width + x] = row[i] * 256 + row[i + 1] + row[i + 2] / 256f - 32768;
            }
            (previous, row) = (row, previous);
        }
        return result;
    }

    private static int Paeth(int a, int b, int c)
    {
        int da = Math.Abs(b - c), db = Math.Abs(a - c), dc = Math.Abs(a + b - 2 * c);
        return da <= db && da <= dc ? a : db <= dc ? b : c;
    }

    internal static float[] Terrain(SheetPlan sheet, int nx, int ny, string directory, CancellationToken stop)
    {
        int z = sheet.Grid.Dem;
        var tiles = new Dictionary<(int, int), float[]>();
        foreach (var tile in sheet.Tiles(z))
        {
            stop.ThrowIfCancellationRequested();
            string file = Path.Combine(directory, "d", tile.Name + ".png");
            if (new FileInfo(file) is { Exists: true, Length: > 0 })
                tiles[(tile.X, tile.Y)] = MapDownload.Use(file, bytes => Decode(bytes));
        }

        double At(int x, int y) => tiles.TryGetValue((x >> 8, y >> 8), out var tile)
            ? tile[(y & 255) * 256 + (x & 255)] : 0;

        var h = new float[nx * ny];
        double scale = (256 << z) / MapPoint.World;
        for (int j = 0; j < ny; j++)
        {
            stop.ThrowIfCancellationRequested();
            double y = (MapPoint.World / 2 - sheet.NorthEast.N + j * sheet.D / (ny - 1)) * scale - 0.5;
            int v = (int)Math.Floor(y);
            double b = y - v;
            for (int i = 0; i < nx; i++)
            {
                double x = (MapPoint.World / 2 + sheet.SouthWest.E + i * sheet.W / (nx - 1)) * scale - 0.5;
                int u = (int)Math.Floor(x);
                double a = x - u;
                h[j * nx + i] = (float)Math.Max(0, (At(u, v) * (1 - a) + At(u + 1, v) * a) * (1 - b)
                    + (At(u, v + 1) * (1 - a) + At(u + 1, v + 1) * a) * b);
            }
        }
        int passes = sheet.Kind switch { "wide" => 4, "street" => 6, _ => 1 };
        var copy = new float[h.Length];
        for (int pass = 0; pass < passes; pass++)
        {
            stop.ThrowIfCancellationRequested();
            h.CopyTo(copy, 0);
            for (int j = 1; j < ny - 1; j++)
                for (int i = j * nx + 1; i < (j + 1) * nx - 1; i++)
                    h[i] = (4 * copy[i] + 2 * (copy[i - 1] + copy[i + 1] + copy[i - nx] + copy[i + nx])
                        + copy[i - nx - 1] + copy[i - nx + 1] + copy[i + nx - 1] + copy[i + nx + 1]) / 16;
        }
        return h;
    }
}
