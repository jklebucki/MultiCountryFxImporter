using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Core.Interfaces;

/// <summary>
/// The single import pipeline used by manual imports (API/UI) and scheduled imports (Worker):
/// company profile → IFS company currencies → bank rates → IFS import.
/// </summary>
public interface ICurrencyRatesImportService
{
    Task<ImportRunResult> RunAsync(ImportRunRequest request, CancellationToken cancellationToken);
}
