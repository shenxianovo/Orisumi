using System.Text;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using ZstdSharp;

internal static class TranscriptSegments
{
    internal static IEnumerable<string> Paths(string root, string source)
    {
        var store = new Store(root);
        return store.FactStreams(source).SelectMany(id => store.Segments("facts", source, id)).Select(s => s.Path);
    }

    internal static string? Latest(string root, string source) => Paths(root, source).LastOrDefault();

    internal static void Validate(string root, string source)
    {
        var paths = Paths(root, source).ToArray();
        if (paths.Length == 0) throw new Exception($"No {source} segments");
        foreach (var path in paths)
        {
            var result = SegmentChecker.Check(path);
            if (!result.Valid) throw new Exception($"{path}: {string.Join(", ", result.Errors)}");
        }
    }

    internal static string Raw(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        using var decoder = new Decompressor();
        return Encoding.UTF8.GetString(decoder.Unwrap((byte[])command.ExecuteScalar()!));
    }
}
