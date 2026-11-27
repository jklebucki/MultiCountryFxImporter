using System.Text.Json.Serialization;

namespace MultiCountryFxImporter.Core.Models;

/// <summary>
/// An IFS environment the importer can write to, with the connection to the CurrencyRates API (AJKCloudBridge)
/// that serves it. Managed in the application (IFS Environments page) and stored in the importer database (importer.db);
/// the secret is stored encrypted (see <see cref="IfsConnectionSettings.ProtectedSecret"/>).
/// </summary>
public sealed class IfsEnvironmentDefinition
{
    /// <summary>Environment code used in the application (schedule, company profiles, imports).</summary>
    public string Code { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Production environment: manual imports require an explicit typed confirmation.</summary>
    public bool IsProduction { get; set; }

    /// <summary>Environment preselected in the UI and used by legacy calls without an environment.</summary>
    public bool IsDefault { get; set; }

    /// <summary>Disabled environments are hidden in the UI and rejected by imports (manual and scheduled).</summary>
    public bool Enabled { get; set; } = true;

    public IfsConnectionSettings Connection { get; set; } = new();
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IfsAuthType
{
    None,

    /// <summary>Secret sent in a request header (<see cref="IfsConnectionSettings.ApiKeyHeader"/>).</summary>
    ApiKey,

    /// <summary>HTTP Basic: <see cref="IfsConnectionSettings.Username"/> + secret as password.</summary>
    Basic,

    /// <summary>Static bearer token (the secret).</summary>
    Bearer,

    /// <summary>OAuth2 client credentials: token from <see cref="IfsConnectionSettings.TokenUrl"/>, secret = client secret.</summary>
    OAuth2ClientCredentials
}

public sealed class IfsConnectionSettings
{
    public const string DefaultApiKeyHeader = "X-Api-Key";

    /// <summary>Base URL of the CurrencyRates API, e.g. http://bridge:5144/.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Environment name expected by the CurrencyRates API in its URLs; defaults to the environment code.</summary>
    public string? RemoteEnvironment { get; set; }

    public int TimeoutSeconds { get; set; } = 60;

    public IfsAuthType AuthType { get; set; } = IfsAuthType.None;

    public string? ApiKeyHeader { get; set; }

    public string? Username { get; set; }

    public string? TokenUrl { get; set; }

    public string? ClientId { get; set; }

    public string? Scope { get; set; }

    /// <summary>
    /// The secret (API key, password, bearer token or client secret) encrypted with ASP.NET Core Data Protection.
    /// Never returned by the API and never logged; only the API and the Worker can decrypt it with the shared key ring.
    /// </summary>
    public string? ProtectedSecret { get; set; }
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

    /// <summary>Copy of the configuration without encrypted secrets, for API responses.</summary>
    public static WorkerScheduleFile WithoutSecrets(this WorkerScheduleFile file)
        => new()
        {
            IfsEnvironments = file.IfsEnvironments.Select(env => env.WithoutSecret()).ToList(),
            CompanyProfiles = file.CompanyProfiles,
            WorkerSchedule = file.WorkerSchedule,
            ProfilesMigratedFromLegacy = file.ProfilesMigratedFromLegacy,
            EnvironmentsMigratedFromSettings = file.EnvironmentsMigratedFromSettings
        };

    public static IfsEnvironmentDefinition WithoutSecret(this IfsEnvironmentDefinition env)
        => new()
        {
            Code = env.Code,
            DisplayName = env.DisplayName,
            Description = env.Description,
            IsProduction = env.IsProduction,
            IsDefault = env.IsDefault,
            Enabled = env.Enabled,
            Connection = new IfsConnectionSettings
            {
                BaseUrl = env.Connection.BaseUrl,
                RemoteEnvironment = env.Connection.RemoteEnvironment,
                TimeoutSeconds = env.Connection.TimeoutSeconds,
                AuthType = env.Connection.AuthType,
                ApiKeyHeader = env.Connection.ApiKeyHeader,
                Username = env.Connection.Username,
                TokenUrl = env.Connection.TokenUrl,
                ClientId = env.Connection.ClientId,
                Scope = env.Connection.Scope,
                ProtectedSecret = null
            }
        };
}
