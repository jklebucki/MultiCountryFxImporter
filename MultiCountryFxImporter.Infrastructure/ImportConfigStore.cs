using System.Text.Json;
using System.Text.Json.Serialization;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// File-backed store for worker-schedule.json. Shared by the API (read/write) and the Worker (read).
/// Files without company profiles are migrated in memory from legacy schedule entries
/// (company + bankModule) and persisted on the next save; the previous file is kept as *.bak.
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

    public ImportConfigStore(string path)
    {
        FilePath = Path.GetFullPath(path);
    }

    public string FilePath { get; }

    public async Task<WorkerScheduleFile> ReadAsync(CancellationToken cancellationToken)
    {
        var file = await ReadRawAsync(cancellationToken);
        Normalize(file);
        return file;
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
            Normalize(file);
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
            Normalize(file);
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
        var content = JsonSerializer.Serialize(file, JsonOptions);
        var tempPath = FilePath + ".tmp";
        await File.WriteAllTextAsync(tempPath, content, cancellationToken);
        File.Move(tempPath, FilePath, true);
    }

    internal static void Normalize(WorkerScheduleFile file)
    {
        file.CompanyProfiles ??= new List<CompanyImportProfile>();
        file.WorkerSchedule ??= new WorkerScheduleOptions();
        file.WorkerSchedule.Environments ??= new List<WorkerScheduleEntry>();

        foreach (var entry in file.WorkerSchedule.Environments)
        {
            entry.Environment = (entry.Environment ?? string.Empty).Trim();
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
                .Select(env => env.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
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
