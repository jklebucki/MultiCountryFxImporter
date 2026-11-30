using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// Import run history in a small SQLite database next to worker-schedule.json.
/// Written by both the API (manual imports) and the Worker (scheduled imports); WAL mode allows concurrent access.
/// </summary>
public sealed class SqliteImportHistoryStore : IImportHistoryStore
{
    private const string Columns =
        "id, started_at_utc, duration_ms, trigger, user_name, environment, company, bank_module, mode, date_from, date_to, " +
        "status, failure_kind, total_rates, successful_rates, failed_rates, valid_from_dates, missing_currencies, message, already_existing_rates";

    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public SqliteImportHistoryStore(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task<long> AddAsync(ImportRunResult result, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO import_runs (started_at_utc, duration_ms, trigger, user_name, environment, company, bank_module, mode,
                date_from, date_to, status, failure_kind, total_rates, successful_rates, failed_rates,
                valid_from_dates, missing_currencies, message, details_json, already_existing_rates)
            VALUES ($started, $duration, $trigger, $user, $environment, $company, $bank, $mode,
                $from, $to, $status, $failure, $total, $successful, $failed,
                $validFrom, $missing, $message, $details, $existing);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$started", result.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$duration", result.DurationMs);
        command.Parameters.AddWithValue("$trigger", result.Trigger.ToString());
        command.Parameters.AddWithValue("$user", (object?)result.User ?? DBNull.Value);
        command.Parameters.AddWithValue("$environment", result.Environment);
        command.Parameters.AddWithValue("$company", result.Company);
        command.Parameters.AddWithValue("$bank", result.BankModule);
        command.Parameters.AddWithValue("$mode", result.Mode.ToString());
        command.Parameters.AddWithValue("$from", (object?)FormatDate(result.From) ?? DBNull.Value);
        command.Parameters.AddWithValue("$to", (object?)FormatDate(result.To) ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", result.Status.ToString());
        command.Parameters.AddWithValue("$failure", result.FailureKind.ToString());
        command.Parameters.AddWithValue("$total", result.TotalRates);
        command.Parameters.AddWithValue("$successful", result.SuccessfulRates);
        command.Parameters.AddWithValue("$failed", result.FailedRates);
        command.Parameters.AddWithValue("$validFrom", string.Join(",", result.Dates.Select(date => FormatDate(date.ValidFrom))));
        command.Parameters.AddWithValue("$missing", string.Join(",", result.MissingCurrencies));
        command.Parameters.AddWithValue("$message", (object?)result.Message ?? DBNull.Value);
        command.Parameters.AddWithValue("$details", JsonSerializer.Serialize(result.Dates, ImportConfigStore.JsonOptions));
        command.Parameters.AddWithValue("$existing", result.AlreadyExistingRates);

        var id = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<ImportHistoryEntry>> GetRecentAsync(string? company, int take, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = string.IsNullOrWhiteSpace(company)
            ? $"SELECT {Columns} FROM import_runs ORDER BY id DESC LIMIT $take;"
            : $"SELECT {Columns} FROM import_runs WHERE company = $company ORDER BY id DESC LIMIT $take;";
        command.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 500));
        if (!string.IsNullOrWhiteSpace(company))
        {
            command.Parameters.AddWithValue("$company", company.Trim().ToUpperInvariant());
        }

        return await ReadEntriesAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<ImportHistoryEntry>> GetLatestPerCompanyAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {Columns} FROM import_runs
            WHERE id IN (SELECT MAX(id) FROM import_runs GROUP BY environment, company)
            ORDER BY company, environment;
            """;
        return await ReadEntriesAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<ImportHistoryEntry>> GetSinceAsync(DateTime sinceUtc, int take, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // started_at_utc is stored in the round-trip format ("O", UTC), so text order is time order.
        command.CommandText = $"SELECT {Columns} FROM import_runs WHERE started_at_utc >= $since ORDER BY id LIMIT $take;";
        command.Parameters.AddWithValue("$since", DateTime.SpecifyKind(sinceUtc.ToUniversalTime(), DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 5000));
        return await ReadEntriesAsync(command, cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        if (!_initialized)
        {
            await InitializeAsync(connection, cancellationToken);
        }

        return connection;
    }

    private async Task InitializeAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS import_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    started_at_utc TEXT NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    trigger TEXT NOT NULL,
                    user_name TEXT NULL,
                    environment TEXT NOT NULL,
                    company TEXT NOT NULL,
                    bank_module TEXT NOT NULL,
                    mode TEXT NOT NULL,
                    date_from TEXT NULL,
                    date_to TEXT NULL,
                    status TEXT NOT NULL,
                    failure_kind TEXT NOT NULL,
                    total_rates INTEGER NOT NULL,
                    successful_rates INTEGER NOT NULL,
                    failed_rates INTEGER NOT NULL,
                    valid_from_dates TEXT NOT NULL,
                    missing_currencies TEXT NOT NULL,
                    message TEXT NULL,
                    details_json TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_import_runs_company ON import_runs (company, environment, id);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);

            // Columns added after the first release.
            await using var columns = connection.CreateCommand();
            columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('import_runs') WHERE name = 'already_existing_rates';";
            if (Convert.ToInt64(await columns.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
            {
                await using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE import_runs ADD COLUMN already_existing_rates INTEGER NOT NULL DEFAULT 0;";
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static async Task<IReadOnlyList<ImportHistoryEntry>> ReadEntriesAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var entries = new List<ImportHistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new ImportHistoryEntry
            {
                Id = reader.GetInt64(0),
                StartedAtUtc = DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                DurationMs = reader.GetInt64(2),
                Trigger = Enum.TryParse<ImportTrigger>(reader.GetString(3), out var trigger) ? trigger : ImportTrigger.Manual,
                User = reader.IsDBNull(4) ? null : reader.GetString(4),
                Environment = reader.GetString(5),
                Company = reader.GetString(6),
                BankModule = reader.GetString(7),
                Mode = Enum.TryParse<ImportMode>(reader.GetString(8), out var mode) ? mode : ImportMode.Current,
                From = ParseDate(reader.IsDBNull(9) ? null : reader.GetString(9)),
                To = ParseDate(reader.IsDBNull(10) ? null : reader.GetString(10)),
                Status = Enum.TryParse<ImportRunStatus>(reader.GetString(11), out var status) ? status : ImportRunStatus.Failed,
                FailureKind = Enum.TryParse<ImportFailureKind>(reader.GetString(12), out var failure) ? failure : ImportFailureKind.None,
                TotalRates = reader.GetInt32(13),
                SuccessfulRates = reader.GetInt32(14),
                FailedRates = reader.GetInt32(15),
                ValidFromDates = SplitList(reader.GetString(16)),
                MissingCurrencies = SplitList(reader.GetString(17)),
                Message = reader.IsDBNull(18) ? null : reader.GetString(18),
                AlreadyExistingRates = reader.GetInt32(19)
            });
        }

        return entries;
    }

    private static List<string> SplitList(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string? FormatDate(DateOnly? date)
        => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? ParseDate(string? value)
        => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
}
