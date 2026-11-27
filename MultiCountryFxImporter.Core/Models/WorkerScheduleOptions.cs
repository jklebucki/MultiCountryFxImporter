using System.Text.Json.Serialization;

namespace MultiCountryFxImporter.Core.Models;

public sealed class WorkerScheduleOptions
{
    public List<WorkerScheduleEntry> Environments { get; set; } = new();
}

public sealed class WorkerScheduleEntry
{
    public string Environment { get; set; } = "TEST";
    public string Company { get; set; } = "KFT";

    /// <summary>
    /// Legacy field. The bank is now taken from the company profile; the value is only read
    /// to migrate old schedule files and is dropped when the schedule is saved.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BankModule { get; set; }

    public string RunAtLocalTime { get; set; } = "02:00:00";
}

/// <summary>
/// The import configuration: IFS environments, company import profiles and the worker schedule
/// (stored in importer.db; also the format of the legacy worker-schedule.json).
/// </summary>
public sealed class WorkerScheduleFile
{
    public List<IfsEnvironmentDefinition> IfsEnvironments { get; set; } = new();

    public List<CompanyImportProfile> CompanyProfiles { get; set; } = new();

    public WorkerScheduleOptions WorkerSchedule { get; set; } = new();

    /// <summary>
    /// True when the file had no company profiles and they were generated from legacy schedule entries.
    /// The profiles are persisted on the next save.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProfilesMigratedFromLegacy { get; set; }

    /// <summary>
    /// True when the file had no IFS environments and they were taken from appsettings
    /// (CurrencyRatesApi:AvailableEnvironments / DefaultIfsEnvironment). Persisted on the next save.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnvironmentsMigratedFromSettings { get; set; }
}
