using System.Text.Json;
using System.Text.Json.Serialization;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// File-backed store for worker-schedule.json. Shared by the API (read/write) and the Worker (read).
/// Migrations are applied in memory and persisted on the next save (the previous file is kept as *.bak):
/// files without company profiles get them from legacy schedule entries (company + bankModule), and files
/// without IFS environments get them from the seed taken from appsettings (CurrencyRatesApi section).
/// </summary>
public sealed class ImportConfigStore : IImportConfigStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly IReadOnlyList<IfsEnvironmentDefinition> _environmentSeed;
    private readonly string? _defaultBaseUrl;

    /// <param name="path">Path of worker-schedule.json.</param>
    /// <param name="environmentSeed">IFS environments used when the file has none yet (legacy appsettings values).</param>
    /// <param name="defaultBaseUrl">CurrencyRates API URL given to environments without one (legacy CurrencyRatesApi:BaseUrl).</param>
    public ImportConfigStore(string path, IEnumerable<IfsEnvironmentDefinition>? environmentSeed = null, string? defaultBaseUrl = null)
    {
        FilePath = Path.GetFullPath(path);
        _environmentSeed = environmentSeed?.ToList() ?? new List<IfsEnvironmentDefinition>();
        _defaultBaseUrl = string.IsNullOrWhiteSpace(defaultBaseUrl) ? null : defaultBaseUrl.Trim();
    }

    /// <summary>Builds the environment seed from the legacy appsettings values.</summary>
    public static IReadOnlyList<IfsEnvironmentDefinition> SeedFromSettings(IEnumerable<string> availableEnvironments, string? defaultEnvironment)
    {
        var codes = availableEnvironments
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var normalizedDefault = defaultEnvironment?.Trim().ToUpperInvariant();
        if (codes.Count == 0 && !string.IsNullOrWhiteSpace(normalizedDefault))
        {
            codes.Add(normalizedDefault);
        }

        return codes
            .Select(code => new IfsEnvironmentDefinition
            {
                Code = code,
                DisplayName = code,
                IsProduction = code is "PROD" or "PRODUCTION",
                IsDefault = code == normalizedDefault,
                Enabled = true
            })
            .ToList();
    }

    public string FilePath { get; }

    public async Task<WorkerScheduleFile> ReadAsync(CancellationToken cancellationToken)
    {
        var file = await ReadRawAsync(cancellationToken);
        Normalize(file, _environmentSeed, _defaultBaseUrl);
        return file;
    }

    public async Task<WorkerScheduleFile> SaveEnvironmentsAsync(
        IReadOnlyList<IfsEnvironmentDefinition> environments,
        CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var file = await ReadAsync(cancellationToken);
            file.IfsEnvironments = environments.ToList();
            Normalize(file, _environmentSeed, _defaultBaseUrl);
            await WriteAsync(file, cancellationToken);
            return file;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> PersistMigrationsAsync(CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var file = await ReadAsync(cancellationToken);
            if (!file.ProfilesMigratedFromLegacy && !file.EnvironmentsMigratedFromSettings)
            {
                return false;
            }

            await WriteAsync(file, cancellationToken);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkerScheduleFile> SaveProfilesAsync(
        IReadOnlyList<CompanyImportProfile> profiles,
        CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var file = await ReadAsync(cancellationToken);
            file.CompanyProfiles = profiles.ToList();
            Normalize(file, _environmentSeed, _defaultBaseUrl);
            await WriteAsync(file, cancellationToken);
            return file;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkerScheduleFile> SaveScheduleAsync(
        WorkerScheduleOptions schedule,
        CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var file = await ReadAsync(cancellationToken);
            file.WorkerSchedule = schedule;
            Normalize(file, _environmentSeed, _defaultBaseUrl);
            await WriteAsync(file, cancellationToken);
            return file;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<WorkerScheduleFile> ReadRawAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return new WorkerScheduleFile();
        }

        var content = await File.ReadAllTextAsync(FilePath, cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return new WorkerScheduleFile();
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerScheduleFile>(content, JsonOptions) ?? new WorkerScheduleFile();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Import configuration file '{FilePath}' is not valid JSON: {ex.Message}", ex);
        }
    }

    private async Task WriteAsync(WorkerScheduleFile file, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(FilePath))
        {
            File.Copy(FilePath, FilePath + ".bak", true);
        }

        foreach (var entry in file.WorkerSchedule.Environments)
        {
            entry.BankModule = null;
        }

        file.ProfilesMigratedFromLegacy = false;
        file.EnvironmentsMigratedFromSettings = false;
        var content = JsonSerializer.Serialize(file, JsonOptions);
        var tempPath = FilePath + ".tmp";
        await File.WriteAllTextAsync(tempPath, content, cancellationToken);
        File.Move(tempPath, FilePath, true);
    }

    internal static void Normalize(
        WorkerScheduleFile file,
        IReadOnlyList<IfsEnvironmentDefinition>? environmentSeed = null,
        string? defaultBaseUrl = null)
    {
        file.IfsEnvironments ??= new List<IfsEnvironmentDefinition>();
        file.CompanyProfiles ??= new List<CompanyImportProfile>();
        file.WorkerSchedule ??= new WorkerScheduleOptions();
        file.WorkerSchedule.Environments ??= new List<WorkerScheduleEntry>();

        if (file.IfsEnvironments.Count == 0 && environmentSeed is { Count: > 0 })
        {
            file.IfsEnvironments = environmentSeed
                .Select(env => new IfsEnvironmentDefinition
                {
                    Code = env.Code,
                    DisplayName = env.DisplayName,
                    Description = env.Description,
                    IsProduction = env.IsProduction,
                    IsDefault = env.IsDefault,
                    Enabled = env.Enabled,
                    Connection = env.Connection ?? new IfsConnectionSettings()
                })
                .ToList();
            file.EnvironmentsMigratedFromSettings = true;
        }

        NormalizeEnvironments(file.IfsEnvironments);

        if (defaultBaseUrl is not null)
        {
            foreach (var env in file.IfsEnvironments.Where(env => string.IsNullOrWhiteSpace(env.Connection.BaseUrl)))
            {
                env.Connection.BaseUrl = defaultBaseUrl;
                file.EnvironmentsMigratedFromSettings = true;
            }
        }

        foreach (var entry in file.WorkerSchedule.Environments)
        {
            entry.Environment = (entry.Environment ?? string.Empty).Trim().ToUpperInvariant();
            entry.Company = (entry.Company ?? string.Empty).Trim().ToUpperInvariant();
            entry.RunAtLocalTime = (entry.RunAtLocalTime ?? string.Empty).Trim();
            entry.BankModule = string.IsNullOrWhiteSpace(entry.BankModule)
                ? null
                : BankModuleCatalog.NormalizeCode(entry.BankModule);
        }

        if (file.CompanyProfiles.Count == 0 && file.WorkerSchedule.Environments.Count > 0)
        {
            file.CompanyProfiles = MigrateFromLegacySchedule(file.WorkerSchedule.Environments);
            file.ProfilesMigratedFromLegacy = file.CompanyProfiles.Count > 0;
        }

        foreach (var profile in file.CompanyProfiles)
        {
            profile.Company = (profile.Company ?? string.Empty).Trim().ToUpperInvariant();
            profile.DisplayName = (profile.DisplayName ?? string.Empty).Trim();
            profile.BankModule = string.IsNullOrWhiteSpace(profile.BankModule)
                ? string.Empty
                : BankModuleCatalog.NormalizeCode(profile.BankModule);
            profile.RefCurrencyCode = NullIfEmpty(profile.RefCurrencyCode)?.ToUpperInvariant();
            profile.CTableNo = NullIfEmpty(profile.CTableNo);
            profile.CurrencyType = string.IsNullOrWhiteSpace(profile.CurrencyType) ? "1" : profile.CurrencyType.Trim();
            profile.Environments = (profile.Environments ?? new List<string>())
                .Where(env => !string.IsNullOrWhiteSpace(env))
                .Select(env => env.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static void NormalizeEnvironments(List<IfsEnvironmentDefinition> environments)
    {
        foreach (var env in environments)
        {
            env.Code = (env.Code ?? string.Empty).Trim().ToUpperInvariant();
            env.DisplayName = string.IsNullOrWhiteSpace(env.DisplayName) ? env.Code : env.DisplayName.Trim();
            env.Description = NullIfEmpty(env.Description);

            var connection = env.Connection ??= new IfsConnectionSettings();
            connection.BaseUrl = NullIfEmpty(connection.BaseUrl);
            connection.RemoteEnvironment = NullIfEmpty(connection.RemoteEnvironment);
            connection.TimeoutSeconds = connection.TimeoutSeconds <= 0 ? 60 : Math.Clamp(connection.TimeoutSeconds, 5, 600);
            connection.ApiKeyHeader = NullIfEmpty(connection.ApiKeyHeader);
            connection.Username = NullIfEmpty(connection.Username);
            connection.TokenUrl = NullIfEmpty(connection.TokenUrl);
            connection.ClientId = NullIfEmpty(connection.ClientId);
            connection.Scope = NullIfEmpty(connection.Scope);
            connection.ProtectedSecret = NullIfEmpty(connection.ProtectedSecret);
        }

        // Exactly one enabled default environment.
        var defaultEnv = environments.FirstOrDefault(env => env.Enabled && env.IsDefault)
            ?? environments.FirstOrDefault(env => env.Enabled);
        foreach (var env in environments)
        {
            env.IsDefault = ReferenceEquals(env, defaultEnv);
        }
    }

    private static List<CompanyImportProfile> MigrateFromLegacySchedule(IEnumerable<WorkerScheduleEntry> entries)
        => entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Company))
            .GroupBy(entry => entry.Company, StringComparer.OrdinalIgnoreCase)
            .Select(group => new CompanyImportProfile
            {
                Company = group.Key,
                DisplayName = group.Key,
                // Legacy behaviour: a missing bankModule meant MNB.
                BankModule = group.Select(entry => entry.BankModule).FirstOrDefault(code => !string.IsNullOrWhiteSpace(code))
                    ?? BankModuleCatalog.MnbCode
            })
            .OrderBy(profile => profile.Company, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
