using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Core.Interfaces;

/// <summary>
/// Reads and writes worker-schedule.json (company import profiles + worker schedule).
/// </summary>
public interface IImportConfigStore
{
    Task<WorkerScheduleFile> ReadAsync(CancellationToken cancellationToken);

    Task<WorkerScheduleFile> SaveProfilesAsync(IReadOnlyList<CompanyImportProfile> profiles, CancellationToken cancellationToken);

    Task<WorkerScheduleFile> SaveScheduleAsync(WorkerScheduleOptions schedule, CancellationToken cancellationToken);
}
