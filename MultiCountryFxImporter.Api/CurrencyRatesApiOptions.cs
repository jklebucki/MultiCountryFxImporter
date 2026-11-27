namespace MultiCountryFxImporter.Api;

public sealed class CurrencyRatesApiOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public string DefaultIfsEnvironment { get; set; } = "TEST";

    // No default items: the configuration binder appends configured items to array defaults,
    // which used to duplicate the environment list.
    public string[] AvailableEnvironments { get; set; } = Array.Empty<string>();

    public IReadOnlyList<string> GetEnvironments()
    {
        var environments = AvailableEnvironments
            .Where(env => !string.IsNullOrWhiteSpace(env))
            .Select(env => env.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (environments.Count == 0 && !string.IsNullOrWhiteSpace(DefaultIfsEnvironment))
        {
            environments.Add(DefaultIfsEnvironment.Trim());
        }

        return environments;
    }

    /// <summary>Returns the configured spelling of the environment, or null when it is not configured.</summary>
    public string? FindEnvironment(string? environment)
    {
        if (string.IsNullOrWhiteSpace(environment))
        {
            return null;
        }

        return GetEnvironments()
            .FirstOrDefault(env => string.Equals(env, environment.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
