using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Core.Interfaces;

public interface IImportHistoryStore
{
    Task<long> AddAsync(ImportRunResult result, CancellationToken cancellationToken);

    Task<IReadOnlyList<ImportHistoryEntry>> GetRecentAsync(string? company, int take, CancellationToken cancellationToken);

    /// <summary>Latest run for every environment + company pair.</summary>
    Task<IReadOnlyList<ImportHistoryEntry>> GetLatestPerCompanyAsync(CancellationToken cancellationToken);

    /// <summary>Runs started at or after <paramref name="sinceUtc"/>, oldest first (at most <paramref name="take"/>).</summary>
    Task<IReadOnlyList<ImportHistoryEntry>> GetSinceAsync(DateTime sinceUtc, int take, CancellationToken cancellationToken);
}
