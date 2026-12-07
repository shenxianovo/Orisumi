using Microsoft.Data.Sqlite;

namespace Orisumi.Capture.Storage;

public static class SqliteCommands
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Table, int Count), string> RowInserts = new();

    public static void InsertRow(this SqliteCommand command, string table, params object?[] values)
    {
        var sql = RowInserts.GetOrAdd((table, values.Length), static key =>
            $"INSERT INTO {key.Table} VALUES({string.Join(',', Enumerable.Range(0, key.Count).Select(i => $"$p{i}"))})");
        command.Execute(sql, values);
    }

    // Parameters bind positionally as $p0, $p1, …; null becomes SQL NULL.
    public static object? Scalar(this SqliteCommand command, string sql, params object?[] values)
    {
        Bind(command, sql, values);
        return command.ExecuteScalar();
    }

    public static int Execute(this SqliteCommand command, string sql, params object?[] values)
    {
        Bind(command, sql, values);
        return command.ExecuteNonQuery();
    }

    private static readonly string[] ParameterNames = Enumerable.Range(0, 32).Select(i => $"$p{i}").ToArray();
    private static string ParameterName(int i) => i < ParameterNames.Length ? ParameterNames[i] : $"$p{i}";

    private static void Bind(SqliteCommand command, string sql, object?[] values)
    {
        if (command.CommandText == sql && command.Parameters.Count == values.Length)
        {
            var bound = 0;
            while (bound < values.Length && command.Parameters[bound].ParameterName == ParameterName(bound))
            {
                command.Parameters[bound].Value = values[bound] ?? DBNull.Value;
                bound++;
            }
            if (bound == values.Length) return;
        }
        command.CommandText = sql;
        command.Parameters.Clear();
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue(ParameterName(i), values[i] ?? DBNull.Value);
    }
}
