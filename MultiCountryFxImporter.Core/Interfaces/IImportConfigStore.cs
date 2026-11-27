using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Core.Interfaces;

/// <summary>
/// Reads and writes the import configuration: IFS environments, company import profiles and the worker schedule
/// (SQLite importer.db; the legacy worker-schedule.json is only imported once).
/// </summary>
public interface IImportConfigStore
{
    Task<WorkerScheduleFile> ReadAsync(CancellationToken cancellationToken);

    Task<WorkerScheduleFile> SaveProfilesAsync(IReadOnlyList<CompanyImportProfile> profiles, CancellationToken cancellationToken);

    Task<WorkerScheduleFile> SaveScheduleAsync(WorkerScheduleOptions schedule, CancellationToken cancellationToken);

    Task<WorkerScheduleFile> SaveEnvironmentsAsync(IReadOnlyList<IfsEnvironmentDefinition> environments, CancellationToken cancellationToken);

    /// <summary>Writes in-memory migrations (legacy profiles, environments from appsettings) to the file. Returns true when the file was written.</summary>
    Task<bool> PersistMigrationsAsync(CancellationToken cancellationToken);
}
