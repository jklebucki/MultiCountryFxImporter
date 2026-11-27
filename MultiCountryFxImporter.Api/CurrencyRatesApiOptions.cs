namespace MultiCountryFxImporter.Api;

public sealed class CurrencyRatesApiOptions
{
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Legacy: only used to seed the IFS environments when worker-schedule.json has none yet.</summary>
    public string DefaultIfsEnvironment { get; set; } = "TEST";

    /// <summary>
    /// Legacy: only used to seed the IFS environments when worker-schedule.json has none yet.
    /// Environments are managed on the IFS Environments page. No default items here: the configuration
    /// binder appends configured items to array defaults.
    /// </summary>
    public string[] AvailableEnvironments { get; set; } = Array.Empty<string>();
}
