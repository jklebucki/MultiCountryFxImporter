using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Core.Interfaces;

public interface IBankCurrencyImporter : ICurrencyImporter
{
    BankModuleDefinition ModuleDefinition { get; }

    /// <summary>
    /// Lightweight availability check of the bank source (latest publication only, no snapshot files).
    /// </summary>
    Task<BankAvailability> ProbeAsync(CancellationToken cancellationToken);
}
