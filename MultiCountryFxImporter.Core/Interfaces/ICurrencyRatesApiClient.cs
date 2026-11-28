using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Core.Interfaces;

public interface ICurrencyRatesApiClient
{
    Task<IReadOnlyList<CompanyCurrencyDefinition>> GetCompanyCurrenciesAsync(
        string environment,
        string company,
        CancellationToken cancellationToken);

    /// <summary>Reads one stored rate; null when IFS has no rate with exactly this ValidFrom.</summary>
    Task<IfsCurrencyRate?> GetRateAsync(
        string environment,
        string company,
        string currencyType,
        string currencyCode,
        DateOnly validFrom,
        CancellationToken cancellationToken);

    Task<CurrencyRatesImportResponse> ImportRatesAsync(
        string environment,
        CurrencyRatesImportRequest request,
        CancellationToken cancellationToken);
}
