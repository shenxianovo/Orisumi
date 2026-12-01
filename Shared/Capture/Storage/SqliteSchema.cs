using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Orisumi.Core;

namespace Orisumi.Capture.Storage;

// Creates or extends a database from the shared Schema/ and the collector's own Schema/.
public static partial class SqliteSchema
{
    private const string Prefix = "Schema.";

    internal static IReadOnlyList<string> Differences(IEnumerable<(string Name, string Sql)> previous,
        IEnumerable<(string Name, string Sql)> current)
    {
        using var oldDatabase = CreateExpected(previous);
        using var newDatabase = CreateExpected(current);
        using var actual = oldDatabase.CreateCommand();
        using var expected = newDatabase.CreateCommand();
        var differences = Differences(actual, expected, reportRemovedTables: true).Differences;
        if (differences.Count > 0) return differences;
        // Comparing passes some columns SQLite cannot add, such as UNIQUE ones; run the upgrade a collector would run.
        try { Upgrade(actual, expected, store: null); }
        catch (IOException error) { return error.Message.Split('\n').Skip(1).ToArray(); }
        return [];
    }

    public static void EnsureCreated(SqliteConnection connection, Assembly source, string databaseId, string platform, string? hardwareUuid,
        string? store = null, string? machineGuid = null)
    {
        // Serialize the schema check and any changes with other collector opens.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*'";
        if ((long)command.ExecuteScalar()! == 0)
        {
            CreateObjects(command, Resources(source));
            command.CommandText = DatabaseIdentity;
            command.Parameters.AddWithValue("$id", databaseId);
            command.Parameters.AddWithValue("$platform", platform);
            command.Parameters.AddWithValue("$hardware_uuid", (object?)hardwareUuid ?? DBNull.Value);
            command.Parameters.AddWithValue("$machine_guid", (object?)machineGuid ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        else
        {
            using var expected = CreateExpected(Resources(source));
            using var definition = expected.CreateCommand();
            Upgrade(command, definition, store);
        }
        transaction.Commit();
    }

    private static SqliteConnection CreateExpected(IEnumerable<(string Name, string Sql)> resources)
    {
        var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True;Pooling=False");
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            CreateObjects(command, resources);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static IEnumerable<(string Name, string Sql)> Resources(Assembly source)
    {
        foreach (var assembly in new[] { typeof(SqliteSchema).Assembly, source })
            foreach (var name in assembly.GetManifestResourceNames().Where(name =>
                         name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal)))
            {
                using var stream = assembly.GetManifestResourceStream(name)
                    ?? throw new InvalidOperationException($"Missing schema resource: {name}");
                using var reader = new StreamReader(stream);
                var sql = reader.ReadToEnd();
                yield return (name, assembly == typeof(SqliteSchema).Assembly ? ForPlatform(sql, Platforms.Current) : sql);
            }
    }

    internal static string ForPlatform(string sql, string platform) => sql.Replace("'{platform}'", $"'{platform}'", StringComparison.Ordinal);

    private static void CreateObjects(SqliteCommand command, IEnumerable<(string Name, string Sql)> resources)
    {
        // Both sets are ordered together by file name within each group, as if they were one directory.
        var ordered = resources.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        foreach (var group in new[] { "Tables", "Indexes", "Views" })
            foreach (var (name, sql) in ordered.Where(item => item.Name.StartsWith(Prefix + group + ".", StringComparison.Ordinal)))
            {
                try { command.Execute(sql.ReplaceLineEndings("\n")); }
                catch (SqliteException error)
                {
                    throw new IOException($"Could not initialize {command.Connection!.DataSource}: {name}: {error.Message}", error);
                }
            }
    }

    private static (List<string> Differences, List<string> CreateTables, List<(string Name, string Sql)> AddColumns)
        Differences(SqliteCommand actual, SqliteCommand expected, bool reportRemovedTables)
    {
        var tables = Objects(actual, "table");
        var createTables = new List<string>();
        var addColumns = new List<(string Name, string Sql)>();
        var differences = new List<string>();
        var expectedTables = Objects(expected, "table");
        // A release owns all tables in its schema. A live database can also contain local tables.
        if (reportRemovedTables)
            foreach (var name in tables.Keys.Except(expectedTables.Keys, StringComparer.Ordinal))
                differences.Add($"{name}: table removed");
        foreach (var (name, sql) in expectedTables)
        {
            if (!tables.TryGetValue(name, out var existing)) createTables.Add(sql);
            else if (existing != sql) CompareTable(actual, expected, name, existing, sql, addColumns, differences);
        }
        return (differences, createTables, addColumns);
    }

    private static void Upgrade(SqliteCommand actual, SqliteCommand expected, string? store)
    {
        var (differences, createTables, addColumns) = Differences(actual, expected, reportRemovedTables: false);
        if (differences.Count != 0) throw Incompatible(actual, store, differences);

        var indexes = Objects(actual, "index");
        var expectedIndexes = Objects(expected, "index");
        var dropIndexes = indexes.Where(index => !SameDefinition(expectedIndexes, index)).Select(index => index.Key).ToArray();
        var createIndexes = expectedIndexes.Where(index => !SameDefinition(indexes, index)).ToArray();
        var views = Objects(actual, "view");
        var expectedViews = Objects(expected, "view");
        if (createTables.Count == 0 && addColumns.Count == 0 && dropIndexes.Length == 0 && createIndexes.Length == 0 &&
            views.Count == expectedViews.Count && views.All(view => SameDefinition(expectedViews, view))) return;

        // A stale view can refer to a missing column and prevent ALTER TABLE from running.
        foreach (var view in views.Keys) actual.Execute($"DROP VIEW {Quote(view)}");
        foreach (var index in dropIndexes) actual.Execute($"DROP INDEX {Quote(index)}");
        foreach (var sql in createTables) actual.Execute(sql);
        foreach (var (column, sql) in addColumns)
        {
            try { actual.Execute(sql); }
            catch (SqliteException error) { throw Incompatible(actual, store, [$"{column}: {error.Message}"], error); }
        }
        foreach (var index in createIndexes) actual.Execute(index.Value);
        foreach (var view in expectedViews.Values) actual.Execute(view);
    }

    private static void CompareTable(SqliteCommand actual, SqliteCommand expected, string table, string actualSql, string expectedSql,
        List<(string Name, string Sql)> addColumns, List<string> differences)
    {
        if (!actualSql.StartsWith("CREATE TABLE ", StringComparison.Ordinal))
        {
            differences.Add($"{table}: table definition changed");
            return;
        }
        var actualColumns = Columns(actual, table);
        var expectedColumns = Columns(expected, table);
        var (actualParts, actualOptions) = TableParts(actualSql);
        var (expectedParts, expectedOptions) = TableParts(expectedSql);
        if (actualParts.Count < actualColumns.Length || expectedParts.Count < expectedColumns.Length)
        {
            differences.Add($"{table}: table definition changed");
            return;
        }
        var existing = actualColumns.Select((column, index) => (Column: column, Part: actualParts[index]))
            .ToDictionary(item => item.Column.Name, StringComparer.Ordinal);
        var expectedNames = expectedColumns.Select(column => column.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var column in actualColumns)
            if (!expectedNames.Contains(column.Name)) differences.Add($"{table}.{column.Name}: column removed");
        // ADD COLUMN appends, and collectors insert by position, so a new database must have the same column order.
        if (actualColumns.All(column => expectedNames.Contains(column.Name)) &&
            !expectedColumns.Take(actualColumns.Length).Select(column => column.Name).SequenceEqual(actualColumns.Select(column => column.Name)))
            differences.Add($"{table}: existing columns must keep their order, and new columns must come last");

        for (var i = 0; i < expectedColumns.Length; i++)
        {
            var column = expectedColumns[i];
            var name = $"{table}.{column.Name}";
            var part = expectedParts[i];
            if (existing.TryGetValue(column.Name, out var previous))
            {
                if (previous.Column.Type != column.Type) differences.Add($"{name}: type changed");
                if (previous.Column.NotNull != column.NotNull) differences.Add($"{name}: notnull changed");
                if (previous.Column.Default != column.Default) differences.Add($"{name}: default changed");
                if (previous.Column.Pk != column.Pk) differences.Add($"{name}: pk changed");
                if (previous.Column == column && previous.Part.Normalized != part.Normalized)
                    differences.Add($"{name}: column definition changed");
            }
            else if (column.NotNull != 0 && column.Default is null) differences.Add($"{name}: new NOT NULL column has no default");
            else if (column.Pk != 0) differences.Add($"{name}: new primary key column");
            else addColumns.Add((name, $"ALTER TABLE {Quote(table)} ADD COLUMN {part.Sql}"));
        }
        if (!actualParts.Skip(actualColumns.Length).Select(part => part.Normalized)
                .SequenceEqual(expectedParts.Skip(expectedColumns.Length).Select(part => part.Normalized)))
            differences.Add($"{table}: table constraints changed");
        if (actualOptions != expectedOptions) differences.Add($"{table}: table options changed");
    }

    private static (List<TablePart> Parts, string Options) TableParts(string sql)
    {
        var parts = new List<TablePart>();
        var tokens = new List<string>();
        var depth = 0;
        var start = -1;
        foreach (Match token in TableTokens().Matches(sql))
        {
            if (token.Groups["trivia"].Success) continue;
            var value = token.Value;
            if (start < 0)
            {
                if (value == "(") { start = token.Index + 1; depth = 1; }
                continue;
            }
            // Commas inside expressions, quoted text or comments are part of the definition.
            if (depth == 1 && value is "," or ")")
            {
                parts.Add(new(sql[start..token.Index].Trim(), string.Join(' ', tokens)));
                tokens.Clear();
                start = token.Index + 1;
                if (value == ")") depth = 0;
                continue;
            }
            if (value == "(") depth++;
            else if (value == ")") depth--;
            tokens.Add(token.Groups["word"].Success ? value.ToUpperInvariant() : value);
        }
        return (parts, string.Join(' ', tokens));
    }

    [GeneratedRegex("""(?<trivia>\s+|--[^\r\n]*|/\*[\s\S]*?\*/)|"(?:""|[^"])*"|'(?:''|[^'])*'|`(?:``|[^`])*`|\[[^\]]*\]|(?<word>[\w$]+)|.""")]
    private static partial Regex TableTokens();

    private sealed record TablePart(string Sql, string Normalized);

    private sealed record SchemaColumn(string Name, string Type, long NotNull, string? Default, long Pk);

    private static SchemaColumn[] Columns(SqliteCommand command, string table)
    {
        command.CommandText = """SELECT name,type,"notnull",dflt_value,pk FROM pragma_table_xinfo($table, 'main') ORDER BY cid""";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$table", table);
        using var reader = command.ExecuteReader();
        var columns = new List<SchemaColumn>();
        while (reader.Read())
            columns.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4)));
        return columns.ToArray();
    }

    private static Dictionary<string, string> Objects(SqliteCommand command, string type)
    {
        command.CommandText = "SELECT name,sql FROM sqlite_schema WHERE type=$type AND name NOT GLOB 'sqlite_*' AND sql IS NOT NULL ORDER BY rowid";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$type", type);
        using var reader = command.ExecuteReader();
        var objects = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) objects.Add(reader.GetString(0), reader.GetString(1));
        return objects;
    }

    private static bool SameDefinition(Dictionary<string, string> objects, KeyValuePair<string, string> entry) =>
        objects.TryGetValue(entry.Key, out var sql) && sql == entry.Value;

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static IOException Incompatible(SqliteCommand command, string? store, IReadOnlyList<string> differences, Exception? inner = null)
    {
        var hint = store is not null && IsDevelopmentStore(store)
            ? "\nRun `orisumi-dev reset` with `--store` pointing to this dev instance." : "";
        return new IOException($"Incompatible database schema in {command.Connection!.DataSource}:\n{string.Join('\n', differences)}{hint}", inner);
    }

    private static bool IsDevelopmentStore(string store)
    {
        try { return Instance.Open(store).Name == "dev"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    // The new database records its file ID and host with its structure.
    public const string DatabaseIdentity =
        "INSERT INTO database_identity (singleton,database_id,created_at_utc_ms,platform,hardware_uuid,machine_guid) VALUES (1, $id, CAST(unixepoch('subsec') * 1000 AS INTEGER), $platform, $hardware_uuid, $machine_guid)";
}
