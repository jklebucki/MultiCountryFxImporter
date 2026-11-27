namespace MultiCountryFxImporter.Core.Models;

/// <summary>
/// An IFS environment the importer can write to. The <see cref="Code"/> is the environment name used by the
/// CurrencyRates API (AJKCloudBridge) in <c>/api/CurrencyRates/.../{environmentType}</c>.
/// Managed in the application (IFS Environments page) and stored in worker-schedule.json.
/// </summary>
public sealed class IfsEnvironmentDefinition
{
    public string Code { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Production environment: manual imports require an explicit typed confirmation.</summary>
    public bool IsProduction { get; set; }

    /// <summary>Environment preselected in the UI and used by legacy calls without an environment.</summary>
    public bool IsDefault { get; set; }

    /// <summary>Disabled environments are hidden in the UI and rejected by imports (manual and scheduled).</summary>
    public bool Enabled { get; set; } = true;
}

public static class IfsEnvironmentExtensions
{
    public static IReadOnlyList<IfsEnvironmentDefinition> GetEnabledEnvironments(this WorkerScheduleFile file)
        => file.IfsEnvironments.Where(env => env.Enabled).ToList();

    /// <summary>Finds an environment by code (case-insensitive); by default only enabled ones.</summary>
    public static IfsEnvironmentDefinition? FindEnvironment(this WorkerScheduleFile file, string? code, bool includeDisabled = false)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        return file.IfsEnvironments.FirstOrDefault(env =>
            (includeDisabled || env.Enabled) &&
            string.Equals(env.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static IfsEnvironmentDefinition? GetDefaultEnvironment(this WorkerScheduleFile file)
        => file.IfsEnvironments.FirstOrDefault(env => env.Enabled && env.IsDefault)
           ?? file.IfsEnvironments.FirstOrDefault(env => env.Enabled);
}
