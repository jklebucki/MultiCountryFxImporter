using System.Globalization;
using Microsoft.Data.Sqlite;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// Import configuration (IFS environments, company profiles, worker schedule) in the SQLite database
/// <see cref="ImporterDatabase.FileName"/>, shared by the API and the Worker.
/// <para>
/// On first use the API (<c>allowInitialize: true</c>) imports the legacy worker-schedule.json (with its migrations:
/// profiles from old schedule entries, environments and base URL from appsettings) into the database. The JSON file is
/// left untouched and no longer used. Until that happened the Worker reads the JSON file read-only.
/// </para>
/// </summary>
public sealed class SqliteImportConfigStore : IImportConfigStore
{
    private const string InitializedKey = "config_initialized";

    private readonly string _databasePath;
    private readonly string? _legacyJsonPath;
    private readonly IReadOnlyList<IfsEnvironmentDefinition> _environmentSeed;
    private readonly string? _defaultBaseUrl;
    private readonly bool _allowInitialize;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private volatile bool _initialized;

    public SqliteImportConfigStore(
        string databasePath,
        string? legacyJsonPath = null,
        IEnumerable<IfsEnvironmentDefinition>? environmentSeed = null,
        string? defaultBaseUrl = null,
        bool allowInitialize = true)
    {
        _databasePath = Path.GetFullPath(databasePath);
        _legacyJsonPath = legacyJsonPath is null ? null : Path.GetFullPath(legacyJsonPath);
        _environmentSeed = environmentSeed?.ToList() ?? new List<IfsEnvironmentDefinition>();
        _defaultBaseUrl = defaultBaseUrl;
        _allowInitialize = allowInitialize;
    }

    public string DatabasePath => _databasePath;

    public async Task<WorkerScheduleFile> ReadAsync(CancellationToken cancellationToken)
    {
        await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
        if (!await EnsureInitializedAsync(connection, cancellationToken))
        {
            // Not imported yet and this process may not do it (Worker): read the legacy file without writing.
            return await ReadLegacyAsync(cancellationToken);
        }

        return await LoadAsync(connection, null, cancellationToken);
    }

    public Task<WorkerScheduleFile> SaveEnvironmentsAsync(IReadOnlyList<IfsEnvironmentDefinition> environments, CancellationToken cancellationToken)
        => SaveAsync(file => file.IfsEnvironments = environments.ToList(), cancellationToken);

    public Task<WorkerScheduleFile> SaveProfilesAsync(IReadOnlyList<CompanyImportProfile> profiles, CancellationToken cancellationToken)
        => SaveAsync(file => file.CompanyProfiles = profiles.ToList(), cancellationToken);

    public Task<WorkerScheduleFile> SaveScheduleAsync(WorkerScheduleOptions schedule, CancellationToken cancellationToken)
        => SaveAsync(file => file.WorkerSchedule = schedule, cancellationToken);

    /// <summary>Imports the legacy JSON configuration into the database once. Returns true when it was imported now.</summary>
    public async Task<bool> PersistMigrationsAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return false;
        }

        await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
        var wasInitialized = await ImporterDatabase.GetMetaAsync(connection, InitializedKey, null, cancellationToken) is not null;
        await EnsureInitializedAsync(connection, cancellationToken);
        return !wasInitialized && _initialized;
    }

    private async Task<WorkerScheduleFile> SaveAsync(Action<WorkerScheduleFile> apply, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await ImporterDatabase.OpenAsync(_databasePath, cancellationToken);
            if (!await EnsureInitializedAsync(connection, cancellationToken))
            {
                throw new InvalidOperationException("The import configuration database has not been initialized yet (start the API first).");
            }

            await using var transaction = connection.BeginTransaction();
            var file = await LoadAsync(connection, transaction, cancellationToken);
            apply(file);
            ImportConfigStore.Normalize(file);
            await WriteAllAsync(connection, transaction, file, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return file;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<bool> EnsureInitializedAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return true;
        }

        if (await ImporterDatabase.GetMetaAsync(connection, InitializedKey, null, cancellationToken) is not null)
        {
            _initialized = true;
            return true;
        }

        if (!_allowInitialize)
        {
            return false;
        }

        // BEGIN IMMEDIATE: only one process imports; the other sees the marker afterwards.
        await using var transaction = connection.BeginTransaction();
        if (await ImporterDatabase.GetMetaAsync(connection, InitializedKey, transaction, cancellationToken) is null)
        {
            var legacy = await ReadLegacyAsync(cancellationToken);
            await WriteAllAsync(connection, transaction, legacy, cancellationToken);
            var source = _legacyJsonPath is not null && File.Exists(_legacyJsonPath) ? _legacyJsonPath : "appsettings";
            await ImporterDatabase.SetMetaAsync(
                connection,
                InitializedKey,
                $"{DateTime.UtcNow:O} from {source}",
                transaction,
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        _initialized = true;
        return true;
    }

    private async Task<WorkerScheduleFile> ReadLegacyAsync(CancellationToken cancellationToken)
    {
        if (_legacyJsonPath is not null && File.Exists(_legacyJsonPath))
        {
            return await new ImportConfigStore(_legacyJsonPath, _environmentSeed, _defaultBaseUrl).ReadAsync(cancellationToken);
        }

        var file = new WorkerScheduleFile();
        ImportConfigStore.Normalize(file, _environmentSeed, _defaultBaseUrl);
        return file;
    }

    private static async Task<WorkerScheduleFile> LoadAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        var file = new WorkerScheduleFile();

        await using (var command = Command(connection, transaction, """
            SELECT code, display_name, description, is_production, is_default, enabled, base_url, remote_environment,
                   timeout_seconds, auth_type, api_key_header, username, token_url, client_id, scope, protected_secret
            FROM ifs_environments ORDER BY sort_order, code;
            """))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                file.IfsEnvironments.Add(new IfsEnvironmentDefinition
                {
                    Code = reader.GetString(0),
                    DisplayName = reader.GetString(1),
                    Description = NullableString(reader, 2),
                    IsProduction = reader.GetInt64(3) != 0,
                    IsDefault = reader.GetInt64(4) != 0,
                    Enabled = reader.GetInt64(5) != 0,
                    Connection = new IfsConnectionSettings
                    {
                        BaseUrl = NullableString(reader, 6),
                        RemoteEnvironment = NullableString(reader, 7),
                        TimeoutSeconds = reader.GetInt32(8),
                        AuthType = Enum.TryParse<IfsAuthType>(reader.GetString(9), out var auth) ? auth : IfsAuthType.None,
                        ApiKeyHeader = NullableString(reader, 10),
                        Username = NullableString(reader, 11),
                        TokenUrl = NullableString(reader, 12),
                        ClientId = NullableString(reader, 13),
                        Scope = NullableString(reader, 14),
                        ProtectedSecret = NullableString(reader, 15)
                    }
                });
            }
        }

        var profileEnvironments = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        await using (var command = Command(connection, transaction, "SELECT company, environment FROM company_profile_environments ORDER BY rowid;"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var company = reader.GetString(0);
                if (!profileEnvironments.TryGetValue(company, out var list))
                {
                    profileEnvironments[company] = list = new List<string>();
                }

                list.Add(reader.GetString(1));
            }
        }

        await using (var command = Command(connection, transaction, """
            SELECT company, display_name, bank_module, ref_currency_code, currency_type, default_rate_round, ctable_no,
                   valid_from_policy, enabled
            FROM company_profiles ORDER BY sort_order, company;
            """))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var company = reader.GetString(0);
                file.CompanyProfiles.Add(new CompanyImportProfile
                {
                    Company = company,
                    DisplayName = reader.GetString(1),
                    BankModule = reader.GetString(2),
                    RefCurrencyCode = NullableString(reader, 3),
                    CurrencyType = reader.GetString(4),
                    DefaultDirectCurrencyRateRound = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    CTableNo = NullableString(reader, 6),
                    ValidFromPolicy = Enum.TryParse<ValidFromPolicy>(reader.GetString(7), out var policy) ? policy : ValidFromPolicy.SameDay,
                    Enabled = reader.GetInt64(8) != 0,
                    Environments = profileEnvironments.TryGetValue(company, out var environments) ? environments : new List<string>()
                });
            }
        }

        await using (var command = Command(connection, transaction, "SELECT environment, company, run_at_local_time FROM worker_schedule ORDER BY sort_order;"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                file.WorkerSchedule.Environments.Add(new WorkerScheduleEntry
                {
                    Environment = reader.GetString(0),
                    Company = reader.GetString(1),
                    RunAtLocalTime = reader.GetString(2)
                });
            }
        }

        ImportConfigStore.Normalize(file);
        return file;
    }

    private static async Task WriteAllAsync(SqliteConnection connection, SqliteTransaction transaction, WorkerScheduleFile file, CancellationToken cancellationToken)
    {
        await using (var clear = Command(connection, transaction, """
            DELETE FROM ifs_environments;
            DELETE FROM company_profile_environments;
            DELETE FROM company_profiles;
            DELETE FROM worker_schedule;
            """))
        {
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        var order = 0;
        foreach (var env in file.IfsEnvironments)
        {
            await using var command = Command(connection, transaction, """
                INSERT INTO ifs_environments (code, sort_order, display_name, description, is_production, is_default, enabled,
                    base_url, remote_environment, timeout_seconds, auth_type, api_key_header, username, token_url, client_id, scope, protected_secret)
                VALUES ($code, $order, $name, $description, $production, $default, $enabled,
                    $baseUrl, $remote, $timeout, $auth, $header, $username, $tokenUrl, $clientId, $scope, $secret);
                """);
            command.Parameters.AddWithValue("$code", env.Code);
            command.Parameters.AddWithValue("$order", order++);
            command.Parameters.AddWithValue("$name", env.DisplayName);
            command.Parameters.AddWithValue("$description", ImporterDatabase.Db(env.Description));
            command.Parameters.AddWithValue("$production", env.IsProduction ? 1 : 0);
            command.Parameters.AddWithValue("$default", env.IsDefault ? 1 : 0);
            command.Parameters.AddWithValue("$enabled", env.Enabled ? 1 : 0);
            command.Parameters.AddWithValue("$baseUrl", ImporterDatabase.Db(env.Connection.BaseUrl));
            command.Parameters.AddWithValue("$remote", ImporterDatabase.Db(env.Connection.RemoteEnvironment));
            command.Parameters.AddWithValue("$timeout", env.Connection.TimeoutSeconds);
            command.Parameters.AddWithValue("$auth", env.Connection.AuthType.ToString());
            command.Parameters.AddWithValue("$header", ImporterDatabase.Db(env.Connection.ApiKeyHeader));
            command.Parameters.AddWithValue("$username", ImporterDatabase.Db(env.Connection.Username));
            command.Parameters.AddWithValue("$tokenUrl", ImporterDatabase.Db(env.Connection.TokenUrl));
            command.Parameters.AddWithValue("$clientId", ImporterDatabase.Db(env.Connection.ClientId));
            command.Parameters.AddWithValue("$scope", ImporterDatabase.Db(env.Connection.Scope));
            command.Parameters.AddWithValue("$secret", ImporterDatabase.Db(env.Connection.ProtectedSecret));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        order = 0;
        foreach (var profile in file.CompanyProfiles)
        {
            await using (var command = Command(connection, transaction, """
                INSERT INTO company_profiles (company, sort_order, display_name, bank_module, ref_currency_code, currency_type,
                    default_rate_round, ctable_no, valid_from_policy, enabled)
                VALUES ($company, $order, $name, $bank, $ref, $type, $round, $table, $policy, $enabled);
                """))
            {
                command.Parameters.AddWithValue("$company", profile.Company);
                command.Parameters.AddWithValue("$order", order++);
                command.Parameters.AddWithValue("$name", profile.DisplayName);
                command.Parameters.AddWithValue("$bank", profile.BankModule);
                command.Parameters.AddWithValue("$ref", ImporterDatabase.Db(profile.RefCurrencyCode));
                command.Parameters.AddWithValue("$type", profile.CurrencyType);
                command.Parameters.AddWithValue("$round", ImporterDatabase.Db(profile.DefaultDirectCurrencyRateRound));
                command.Parameters.AddWithValue("$table", ImporterDatabase.Db(profile.CTableNo));
                command.Parameters.AddWithValue("$policy", profile.ValidFromPolicy.ToString());
                command.Parameters.AddWithValue("$enabled", profile.Enabled ? 1 : 0);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var environment in profile.Environments)
            {
                await using var command = Command(connection, transaction,
                    "INSERT OR IGNORE INTO company_profile_environments (company, environment) VALUES ($company, $environment);");
                command.Parameters.AddWithValue("$company", profile.Company);
                command.Parameters.AddWithValue("$environment", environment);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        order = 0;
        foreach (var entry in file.WorkerSchedule.Environments)
        {
            await using var command = Command(connection, transaction, """
                INSERT OR REPLACE INTO worker_schedule (environment, company, run_at_local_time, sort_order)
                VALUES ($environment, $company, $time, $order);
                """);
            command.Parameters.AddWithValue("$environment", entry.Environment);
            command.Parameters.AddWithValue("$company", entry.Company);
            command.Parameters.AddWithValue("$time", entry.RunAtLocalTime);
            command.Parameters.AddWithValue("$order", order++);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
