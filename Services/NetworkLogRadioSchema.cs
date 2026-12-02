using System.Data;
using System.Data.Common;
using MySqlConnector;

namespace SignalTracker.Services;

/// <summary>Explicit additive migration. Never runs on startup or during a read request.</summary>
public static class NetworkLogRadioSchema
{
    public static async Task<int> RunAsync(IConfiguration configuration, bool apply, CancellationToken ct = default)
    {
        var failures = 0;
        foreach (var region in new[] { "IN", "TW" })
        {
            try
            {
                var raw = configuration.GetConnectionString(RfLogUploadStore.ConnectionStringName(region));
                if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("Database configuration is missing.");
                var settings = new MySqlConnectionStringBuilder(raw) { ConnectionTimeout = 10, Pooling = false };
                await using var connection = new MySqlConnection(settings.ConnectionString);
                await connection.OpenAsync(ct);
                foreach (var table in new[] { "tbl_network_log", "tbl_network_log_neighbour" })
                {
                    var missing = await MissingAsync(connection, table, ct);
                    if (apply && missing.Count > 0)
                    {
                        // Fail promptly if a long-lived transaction prevents the metadata lock.
                        await using (var limit = connection.CreateCommand())
                        {
                            limit.CommandText = "SET SESSION lock_wait_timeout=5";
                            await limit.ExecuteNonQueryAsync(ct);
                        }
                        await using var alter = connection.CreateCommand();
                        alter.CommandTimeout = 30;
                        alter.CommandText = $"ALTER TABLE `{table}` " + string.Join(", ", missing.Select(column =>
                            $"ADD COLUMN `{column}` {NetworkLogRadioMetrics.ColumnTypes[column]} NULL")) + ", ALGORITHM=INSTANT";
                        // No fallback to an operation that copies/rebuilds a large live table.
                        await alter.ExecuteNonQueryAsync(ct);
                        missing = await MissingAsync(connection, table, ct);
                    }
                    Console.WriteLine($"{region}: {table}: {(missing.Count == 0 ? "33 dedicated radio columns ready" : "missing: " + string.Join(", ", missing))}.");
                    if (missing.Count > 0) failures++;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{region}: radio schema {(apply ? "migration" : "check")} failed ({ex.GetType().Name}). No row backfill was performed.");
                failures++;
            }
        }
        return failures == 0 ? 0 : 1;
    }

    public static async Task<IReadOnlyList<string>> MissingAsync(DbConnection connection, string table, CancellationToken ct = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COLUMN_NAME,DATA_TYPE,IS_NULLABLE,CHARACTER_MAXIMUM_LENGTH FROM information_schema.columns WHERE table_schema=DATABASE() AND table_name=@table";
        var parameter = command.CreateParameter(); parameter.ParameterName = "@table"; parameter.Value = table; command.Parameters.Add(parameter);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(0);
            if (!NetworkLogRadioMetrics.ColumnTypes.TryGetValue(name, out var expected)) continue;
            var actual = reader.GetString(1);
            var typeMatches = expected == "SMALLINT" ? actual is "smallint" or "int" or "tinyint"
                : expected == "DOUBLE" ? actual is "double" or "float" or "decimal"
                : actual == "varchar" && !reader.IsDBNull(3) && Convert.ToInt64(reader.GetValue(3)) >= 16;
            if (!typeMatches || reader.GetString(2) != "YES") throw new InvalidOperationException($"Incompatible existing column {table}.{name}.");
            found.Add(name);
        }
        return NetworkLogRadioMetrics.ColumnTypes.Keys.Where(column => !found.Contains(column)).ToArray();
    }
}
