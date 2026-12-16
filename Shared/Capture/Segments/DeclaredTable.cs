using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;

namespace Orisumi.Capture.Segments;

public static class DeclaredTable
{
    // Read in declaration order. A missing schema is not an empty snapshot.
    public static SqliteDataReader? Read(SqliteCommand command, SegmentRound round, string table, string scope, long observedAt)
    {
        var schema = (DriftPolicy.Declared)DriftSchemas.For(round.Source)!;
        var required = schema.Objects.Single(o => o.Path == table).Read;
        var drift = new DriftProbe(round, table, scope, observedAt);
        var columns = SegmentDb.Columns(command.Connection!, table).Keys;
        if (columns.Count == 0)
        {
            drift.Broken(table);
            return null;
        }
        foreach (var column in columns) drift.Field(table, column);
        var missing = required.Except(columns, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var column in missing) drift.Broken($"{table}.{column}");
        if (missing.Length != 0) return null;

        command.CommandText = $"SELECT {string.Join(", ", required.Select(SegmentDb.Identifier))} FROM {SegmentDb.Identifier(table)}";
        return command.ExecuteReader();
    }
}
