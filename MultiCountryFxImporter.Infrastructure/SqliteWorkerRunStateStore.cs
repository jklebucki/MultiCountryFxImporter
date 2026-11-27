using System.Globalization;
using System.Text.Json;
using MultiCountryFxImporter.Core.Interfaces;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// Worker run state (last scheduled run per Environment + Company) in the importer database.
/// On first read the legacy worker-run-state.json files are imported once (older entries keyed per bank module
/// are collapsed to Environment + Company, keeping the latest date).
/// </summary>
public sealed class SqliteWorkerRunStateStore : IWorkerRunStateStore
{
    private const string ImportedKey = "run_state_imported";

    private readonly string _databasePath;
    private readonly IReadOnlyList<string> _legacyFiles;

    public SqliteWorkerRunStateStore(string databasePath, params string[] legacyFiles)
    {
        _databasePath = Path.GetFullPath(databasePath);
        _legacyFiles = legacyFiles.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath).Distinct().ToList();
    }

    public static string BuildKey(string environment, string company)
        => string.Join("|", environment.Trim().ToUpperInvariant(), company.Trim().ToUpperInvariant());

    public async Task<Dictionary<string, DateOnly>> ReadAsync(CancellationToken cancellationToken)
    {
        await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
        if (await ImporterDatabase.GetMetaAsync(connection, ImportedKey, null, cancellationToken) is null)
        {
            await using var transaction = connection.BeginTransaction();
            if (await ImporterDatabase.GetMetaAsync(connection, ImportedKey, transaction, cancellationToken) is null)
            {
                var legacy = await ReadLegacyAsync(cancellationToken);
                await WriteRowsAsync(connection, transaction, legacy, cancellationToken);
                await ImporterDatabase.SetMetaAsync(connection, ImportedKey, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), transaction, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        var result = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT environment, company, last_run_date FROM worker_run_state;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (DateOnly.TryParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                result[BuildKey(reader.GetString(0), reader.GetString(1))] = date;
            }
        }

        return result;
    }

    public async Task WriteAsync(IReadOnlyDictionary<string, DateOnly> state, CancellationToken cancellationToken)
    {
        await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await WriteRowsAsync(connection, transaction, state, cancellationToken);
        await ImporterDatabase.SetMetaAsync(connection, ImportedKey, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task WriteRowsAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction,
        IReadOnlyDictionary<string, DateOnly> state,
        CancellationToken cancellationToken)
    {
        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM worker_run_state;";
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var (key, date) in state)
        {
            var parts = key.Split('|');
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            {
                continue;
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO worker_run_state (environment, company, last_run_date) VALUES ($environment, $company, $date)
                ON CONFLICT(environment, company) DO UPDATE SET last_run_date = excluded.last_run_date;
                """;
            command.Parameters.AddWithValue("$environment", parts[0].Trim().ToUpperInvariant());
            command.Parameters.AddWithValue("$company", parts[1].Trim().ToUpperInvariant());
            command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task<Dictionary<string, DateOnly>> ReadLegacyAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in _legacyFiles.Where(File.Exists))
        {
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, cancellationToken));
                if (!TryGetProperty(document.RootElement, "entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var entry in entries.EnumerateArray())
                {
                    var environment = TryGetProperty(entry, "environment", out var env) ? env.GetString() : null;
                    var company = TryGetProperty(entry, "company", out var comp) ? comp.GetString() : null;
                    var lastRun = TryGetProperty(entry, "lastRunDate", out var last) ? last.GetString() : null;
                    if (string.IsNullOrWhiteSpace(environment) || string.IsNullOrWhiteSpace(company) ||
                        !DateOnly.TryParseExact(lastRun, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    {
                        continue;
                    }

                    var key = BuildKey(environment, company);
                    if (!result.TryGetValue(key, out var existing) || existing < date)
                    {
                        result[key] = date;
                    }
                }
            }
            catch (JsonException)
            {
                // A broken legacy file is ignored; at worst a pair runs once more today.
            }
        }

        return result;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
