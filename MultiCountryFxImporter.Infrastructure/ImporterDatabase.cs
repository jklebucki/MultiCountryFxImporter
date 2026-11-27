using Microsoft.Data.Sqlite;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// The importer's configuration database (SQLite, <c>importer.db</c> next to worker-schedule.json), shared by the API
/// and the Worker: IFS environments, company profiles, worker schedule and worker run state.
/// </summary>
public static class ImporterDatabase
{
    public const string FileName = "importer.db";

    private const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS config_meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS ifs_environments (
            code TEXT PRIMARY KEY COLLATE NOCASE,
            sort_order INTEGER NOT NULL,
            display_name TEXT NOT NULL,
            description TEXT NULL,
            is_production INTEGER NOT NULL,
            is_default INTEGER NOT NULL,
            enabled INTEGER NOT NULL,
            base_url TEXT NULL,
            remote_environment TEXT NULL,
            timeout_seconds INTEGER NOT NULL,
            auth_type TEXT NOT NULL,
            api_key_header TEXT NULL,
            username TEXT NULL,
            token_url TEXT NULL,
            client_id TEXT NULL,
            scope TEXT NULL,
            protected_secret TEXT NULL
        );
        CREATE TABLE IF NOT EXISTS company_profiles (
            company TEXT PRIMARY KEY COLLATE NOCASE,
            sort_order INTEGER NOT NULL,
            display_name TEXT NOT NULL,
            bank_module TEXT NOT NULL,
            ref_currency_code TEXT NULL,
            currency_type TEXT NOT NULL,
            default_rate_round INTEGER NULL,
            ctable_no TEXT NULL,
            enabled INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS company_profile_environments (
            company TEXT NOT NULL COLLATE NOCASE,
            environment TEXT NOT NULL COLLATE NOCASE,
            PRIMARY KEY (company, environment)
        );
        CREATE TABLE IF NOT EXISTS worker_schedule (
            environment TEXT NOT NULL COLLATE NOCASE,
            company TEXT NOT NULL COLLATE NOCASE,
            run_at_local_time TEXT NOT NULL,
            sort_order INTEGER NOT NULL,
            PRIMARY KEY (environment, company)
        );
        CREATE TABLE IF NOT EXISTS worker_run_state (
            environment TEXT NOT NULL COLLATE NOCASE,
            company TEXT NOT NULL COLLATE NOCASE,
            last_run_date TEXT NOT NULL,
            PRIMARY KEY (environment, company)
        );
        """;

    private static readonly SemaphoreSlim SchemaLock = new(1, 1);
    private static readonly HashSet<string> InitializedPaths = new(StringComparer.OrdinalIgnoreCase);

    public static string ConnectionString(string databasePath)
        => new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30
        }.ToString();

    /// <summary>Opens a connection and makes sure the schema exists.</summary>
    public static async Task<SqliteConnection> OpenAsync(string databasePath, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connection = new SqliteConnection(ConnectionString(fullPath));
        await connection.OpenAsync(cancellationToken);

        bool initialized;
        lock (InitializedPaths)
        {
            initialized = InitializedPaths.Contains(fullPath);
        }

        if (!initialized)
        {
            await SchemaLock.WaitAsync(cancellationToken);
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = Schema;
                await command.ExecuteNonQueryAsync(cancellationToken);
                await DropColumnIfExistsAsync(connection, "company_profiles", "valid_from_policy", cancellationToken);
                lock (InitializedPaths)
                {
                    InitializedPaths.Add(fullPath);
                }
            }
            finally
            {
                SchemaLock.Release();
            }
        }

        return connection;
    }

    /// <summary>Schema upgrades: columns of earlier versions that are no longer used.</summary>
    private static async Task DropColumnIfExistsAsync(SqliteConnection connection, string table, string column, CancellationToken cancellationToken)
    {
        await using var check = connection.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $column;";
        check.Parameters.AddWithValue("$column", column);
        if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) == 0)
        {
            return;
        }

        await using var drop = connection.CreateCommand();
        drop.CommandText = $"ALTER TABLE {table} DROP COLUMN {column};";
        await drop.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<string?> GetMetaAsync(SqliteConnection connection, string key, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM config_meta WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public static async Task SetMetaAsync(SqliteConnection connection, string key, string value, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO config_meta (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static object Db(string? value) => value is null ? DBNull.Value : value;

    internal static object Db(int? value) => value is null ? DBNull.Value : value.Value;
}
