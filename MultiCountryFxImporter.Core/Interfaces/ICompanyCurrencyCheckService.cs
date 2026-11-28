using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Core.Interfaces;

public interface ICompanyCurrencyCheckService
{
    /// <summary>
    /// Reads the currency setup of a saved company profile in one IFS environment and the newest stored rate of each
    /// currency. Read-only. Returns null when the company profile or the environment does not exist.
    /// </summary>
    Task<CompanyCurrencyCheckResult?> CheckAsync(string company, string environment, CancellationToken cancellationToken);
}
