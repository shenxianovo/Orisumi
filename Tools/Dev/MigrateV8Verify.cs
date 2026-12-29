using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static partial class MigrateV8Command
{
    private static Dictionary<string, TableStats> Statistics(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT GLOB 'sqlite_*' ORDER BY name";
        var names = new List<string>();
        using (var row = cmd.ExecuteReader())
            while (row.Read()) names.Add(row.GetString(0));
        var stats = new Dictionary<string, TableStats>();
        foreach (var name in names)
        {
            var range = SegmentDb.Columns(db, name).ContainsKey("seq") ? "min(seq),max(seq)" : "NULL,NULL";
            cmd.CommandText = $"SELECT count(*),{range} FROM {SegmentDb.Identifier(name)}";
            using var row = cmd.ExecuteReader();
            row.Read();
            stats.Add(name, new(row.GetInt64(0), row.Number(1), row.Number(2)));
        }
        return stats;
    }

    private static Product CheckProduct(Item item, string path)
    {
        var check = SegmentChecker.Check(path);
        Require(check.Valid, $"{path}: {string.Join(", ", check.Errors)}");
        using var source = SegmentDb.Open(item.Input);
        using var staged = DatabaseSnapshot.OpenStandalone(path);
        using var cmd = staged.CreateCommand();
        Require(Inspect(source, item.Key, item.Revision, legacyInput: item.Action == "rewrite") == item.Before, $"Source changed: {item.Input}");
        Require(Inspect(staged, item.Key, item.NewRevision) == item.After &&
            cmd.Scalar("PRAGMA journal_mode") is "delete" && new FileInfo(path).IsReadOnly == (item.Before.SealedAt != null),
            $"Invalid output metadata: {path}");
        var schema = SegmentSchema.Read(staged, item.Key.Category, item.Key.Source);
        Require(Target(schema).SchemaHash == item.SchemaHash &&
            cmd.Scalar("SELECT text FROM _readme") as string == SegmentDescriptions.Readme(schema), $"Incomplete migration: {path}");

        var digest = SegmentReplacement.Digest(path);
        if (item.Action == "copy")
            Require(digest == SegmentReplacement.Digest(item.Input), $"Copy changed: {item.Input}");
        var before = Statistics(source);
        var after = Statistics(staged);
        var addedVersion = item.Key.Category == "statements" && !SegmentDb.Columns(source, "statement").ContainsKey("version");
        Require(before.Count == after.Count, $"Table count changed: {path}");
        foreach (var (name, stats) in before)
        {
            var expected = name == "_fields" && addedVersion ? stats with { Rows = stats.Rows + 1 } : stats;
            Require(after.GetValueOrDefault(name) == expected, $"Row count or seq range changed: {path} / {name}");
        }
        if (addedVersion)
            Require(cmd.Scalar("SELECT 1 FROM statement WHERE version IS NOT at LIMIT 1") == null, $"Wrong initial version: {path}");
        if (item.Key.Source == "antigravity")
        {
            var columns = SegmentDb.Columns(staged, "step");
            if (columns.ContainsKey("input_tokens") && columns.ContainsKey("cache_read_tokens"))
                Require(cmd.Scalar("SELECT 1 FROM step WHERE cache_read_tokens > input_tokens LIMIT 1") == null,
                    $"Cache exceeds input: {path}");
        }
        return new(item.Key, item.NewRevision, digest,
            item.Before.SealedAt == null ? null : SegmentReplacement.Digest(item.Input), before, after);
    }

    // A target may be on a different machine without access to the original store.
    private static (Item Item, Product Product)[] Products(string plan, Store staging, Item[] items)
    {
        var result = Read<Summary>(ResultPath(staging));
        var pending = items.Where(i => i.Action != "skip").ToArray();
        Require(result.PlanSha256 == SegmentReplacement.Digest(plan) && result.Products.Length == pending.Length,
            "The staged result belongs to a different plan");
        var pairs = pending.Zip(result.Products).ToArray();
        foreach (var (item, product) in pairs)
        {
            var path = item.Output(staging);
            Require(product.Key == item.Key && product.Revision == item.NewRevision &&
                !File.Exists(path + "-wal") && !File.Exists(path + "-journal") && SegmentReplacement.Digest(path) == product.Sha256,
                $"Output mismatch: {path}");
        }
        return pairs;
    }

    private static void Verify(string plan, string directory)
    {
        var staging = new Store(directory);
        var items = LoadPlan(plan);
        var products = Products(plan, staging, items);
        foreach (var (item, product) in products)
        {
            var actual = CheckProduct(item, item.Output(staging));
            Require(product.SealedInputSha256 == actual.SealedInputSha256 &&
                product.Before.OrderBy(p => p.Key).SequenceEqual(actual.Before.OrderBy(p => p.Key)) &&
                product.After.OrderBy(p => p.Key).SequenceEqual(actual.After.OrderBy(p => p.Key)), $"Statistics mismatch: {item.Key}");
        }
        CheckHistory(items, staging);
        Console.WriteLine($"Verified {products.Length} segments");
    }

    private sealed record Winner(long Version, long Seq, string Stream, long At, bool Gone, string? Kind, string? Body, string? Note)
    {
        internal bool Beats(Winner other) => Version != other.Version ? Version > other.Version :
            Seq != other.Seq ? Seq > other.Seq : string.CompareOrdinal(Stream, other.Stream) > 0;
    }

    private static void CheckHistory(Item[] items, Store staging)
    {
        var history = new TokenHistory();
        foreach (var item in items)
        {
            if (item.Action == "skip")
                using (var db = SegmentDb.Open(item.Input))
                    Require(Inspect(db, item.Key, item.Revision) == item.Before, $"Source changed: {item.Input}");
            if (item.Key.Source != "antigravity") continue;
            history.Begin(item);
            if (item.Action != "rewrite") continue;
            using var source = SegmentDb.Open(item.Input);
            using var staged = DatabaseSnapshot.OpenStandalone(item.Output(staging));
            if (!SegmentSchema.Read(source, "facts", "antigravity").Kinds.Any(NeedsTokens)) continue;
            Require(history.Project(source).SequenceEqual(Steps(staged)), $"Incorrect step tokens: {item.Input}");
            using var actual = Cursors(staged).GetEnumerator();
            foreach (var (scope, expected) in history.ProjectCursors(source))
                Require(actual.MoveNext() && actual.Current.Scope == scope && JsonNode.DeepEquals(expected, actual.Current.Value),
                    $"Incorrect transcript cursor: {item.Input} / {scope}");
            Require(!actual.MoveNext(), $"Unexpected transcript cursor: {item.Input}");
        }


        var statements = items.Where(i => i.Key.Category == "statements").ToArray();
        var before = Winners(statements, i => i.Input);
        var after = Winners(statements, i => i.Action == "skip" ? i.Input : i.Output(staging));
        Require(before.Count == after.Count && before.All(p => after.GetValueOrDefault(p.Key) == p.Value),
            "Statement winners changed");
    }

    // Follow Rules.Latest across sparse patches, carries and gaps, reading legacy version from at.
    private static Dictionary<string, Winner> Winners(Item[] items, Func<Item, string> path)
    {
        var winners = new Dictionary<string, Winner>();
        foreach (var stream in items.GroupBy(i => i.Key.StreamId))
        {
            var local = new Dictionary<string, Winner>();
            var previous = 0;
            foreach (var item in stream.OrderBy(i => i.Key.SegmentNo))
            {
                if (item.Key.SegmentNo != previous + 1) local.Clear();
                previous = item.Key.SegmentNo;
                var prior = local.Keys.ToHashSet();
                using var db = SegmentDb.Open(path(item));
                var version = SegmentDb.Columns(db, "statement").ContainsKey("version") ? "coalesce(version,0)" : "at";
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"SELECT key,op,at,seq,kind,body_json,note,unknown,{version} FROM statement ORDER BY seq";
                using var row = cmd.ExecuteReader();
                while (row.Read())
                {
                    var key = row.GetString(0);
                    var op = row.GetString(1);
                    if (op == "carry" && prior.Contains(key)) continue;
                    var old = local.GetValueOrDefault(key);
                    if (old?.Gone == true) old = null;
                    var unknown = NamesIn(row.Text(7));
                    string? Field(int index, string name, string? fallback) =>
                        unknown.Contains(name) ? null : row.Text(index) ?? fallback;
                    var candidate = new Winner(row.GetInt64(8), row.GetInt64(3), stream.Key, row.GetInt64(2), op == "gone",
                        Field(4, "kind", old?.Kind), Field(5, "body_json", old?.Body), Field(6, "note", old?.Note));
                    local[key] = candidate;
                    if (!winners.TryGetValue(key, out var best) || candidate.Beats(best)) winners[key] = candidate;
                }
            }
        }
        return winners;
    }
}
