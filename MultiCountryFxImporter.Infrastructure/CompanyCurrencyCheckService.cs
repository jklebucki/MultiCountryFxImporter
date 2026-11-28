using Microsoft.Extensions.Logging;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>
/// Read-only check of a company's currency setup in one IFS environment. The CurrencyRates API can only read a rate
/// for an exact ValidFrom, so the newest rate of every currency is found by walking back day by day from today.
/// </summary>
public sealed class CompanyCurrencyCheckService : ICompanyCurrencyCheckService
{
    /// <summary>Two weeks covers weekends plus the longest bank holiday breaks (e.g. Christmas to New Year).</summary>
    public const int LookbackDays = 14;

    private const int MaxParallelRequests = 8;
    private const int HistoryRunsToScan = 100;

    private readonly IImportConfigStore _configStore;
    private readonly ICurrencyImporterResolver _importerResolver;
    private readonly ICurrencyRatesApiClient _apiClient;
    private readonly IImportHistoryStore _historyStore;
    private readonly ILogger<CompanyCurrencyCheckService> _logger;
    private readonly TimeProvider _timeProvider;

    public CompanyCurrencyCheckService(
        IImportConfigStore configStore,
        ICurrencyImporterResolver importerResolver,
        ICurrencyRatesApiClient apiClient,
        IImportHistoryStore historyStore,
        ILogger<CompanyCurrencyCheckService> logger,
        TimeProvider? timeProvider = null)
    {
        _configStore = configStore;
        _importerResolver = importerResolver;
        _apiClient = apiClient;
        _historyStore = historyStore;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<CompanyCurrencyCheckResult?> CheckAsync(string company, string environment, CancellationToken cancellationToken)
    {
        var config = await _configStore.ReadAsync(cancellationToken);
        var profile = config.CompanyProfiles.FirstOrDefault(item =>
            string.Equals(item.Company, company?.Trim(), StringComparison.OrdinalIgnoreCase));
        var env = config.FindEnvironment(environment, includeDisabled: true);
        if (profile is null || env is null)
        {
            return null;
        }

        BankModuleDefinition? bank = null;
        try
        {
            bank = _importerResolver.Resolve(profile.BankModule).ModuleDefinition;
        }
        catch (KeyNotFoundException)
        {
            // Reported below; the IFS side can still be shown.
        }

        var result = new CompanyCurrencyCheckResult
        {
            Company = profile.Company,
            CompanyDisplayName = string.IsNullOrWhiteSpace(profile.DisplayName) ? null : profile.DisplayName,
            Environment = env.Code,
            EnvironmentDisplayName = env.DisplayName,
            IsProduction = env.IsProduction,
            EnvironmentAllowed = profile.Environments.Count == 0 ||
                                 profile.Environments.Any(item => string.Equals(item, env.Code, StringComparison.OrdinalIgnoreCase)),
            ProfileEnabled = profile.Enabled,
            BankModule = profile.BankModule,
            BankDisplayName = bank?.DisplayName,
            RefCurrencyCode = profile.RefCurrencyCode ?? bank?.DefaultRefCurrencyCode ?? string.Empty,
            CurrencyType = profile.CurrencyType,
            CTableNo = profile.CTableNo ?? bank?.Code ?? profile.BankModule,
            CheckedAtUtc = _timeProvider.GetUtcNow().UtcDateTime,
            SearchedUntil = Today(bank),
            LookbackDays = LookbackDays
        };

        var lastRunTask = FindLastRunAsync(profile.Company, env.Code, cancellationToken);

        IReadOnlyList<CompanyCurrencyDefinition> currencies;
        try
        {
            currencies = await _apiClient.GetCompanyCurrenciesAsync(env.Code, profile.Company, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Currency check: cannot read the currencies of {Company} in {Environment}.", profile.Company, env.Code);
            result.Error = $"Cannot read the company currencies from IFS: {ex.Message}";
            result.LastRun = await lastRunTask;
            return result;
        }

        result.Currencies = currencies
            .Where(item => !string.IsNullOrWhiteSpace(item.CurrencyCode))
            .GroupBy(item => item.CurrencyCode.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.CurrencyCode, StringComparer.OrdinalIgnoreCase)
            .Select(item => new CompanyCurrencyCheckLine
            {
                CurrencyCode = item.CurrencyCode.Trim().ToUpperInvariant(),
                Description = item.Description,
                ConvFactor = item.ConvFactor,
                DecimalsInRate = item.DecimalsInRate,
                Inverted = item.Inverted,
                IsReference = string.Equals(item.CurrencyCode.Trim(), result.RefCurrencyCode, StringComparison.OrdinalIgnoreCase)
            })
            .ToList();

        using var throttle = new SemaphoreSlim(MaxParallelRequests);
        await Task.WhenAll(result.Currencies
            .Where(line => !line.IsReference)
            .Select(line => FindLatestRateAsync(line, result, throttle, cancellationToken)));

        result.LatestValidFrom = result.Currencies
            .Where(line => line.LatestRate is not null)
            .Select(line => (DateOnly?)line.LatestRate!.ValidFrom)
            .Max();
        foreach (var line in result.Currencies)
        {
            Classify(line, result);
        }

        result.LastRun = await lastRunTask;
        return result;
    }

    private async Task FindLatestRateAsync(
        CompanyCurrencyCheckLine line,
        CompanyCurrencyCheckResult result,
        SemaphoreSlim throttle,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < LookbackDays; offset++)
        {
            var day = result.SearchedUntil.AddDays(-offset);
            await throttle.WaitAsync(cancellationToken);
            try
            {
                var rate = await _apiClient.GetRateAsync(
                    result.Environment, result.Company, result.CurrencyType, line.CurrencyCode, day, cancellationToken);
                if (rate is not null)
                {
                    line.LatestRate = rate;
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Currency check: cannot read the {Currency} rate of {Company} in {Environment} for {Day}.",
                    line.CurrencyCode, result.Company, result.Environment, day);
                line.Error = $"Cannot read the rate for {day:yyyy-MM-dd}: {ex.Message}";
                return;
            }
            finally
            {
                throttle.Release();
            }
        }
    }

    private static void Classify(CompanyCurrencyCheckLine line, CompanyCurrencyCheckResult result)
    {
        if (line.IsReference)
        {
            line.Status = CompanyCurrencyCheckStatus.Reference;
            return;
        }

        if (line.Error is not null)
        {
            line.Status = CompanyCurrencyCheckStatus.Error;
            return;
        }

        var rate = line.LatestRate;
        if (rate is null)
        {
            line.Status = CompanyCurrencyCheckStatus.Missing;
            return;
        }

        if (rate.ConvFactor > 0)
        {
            line.RatePerUnit = rate.CurrencyRate / rate.ConvFactor;
        }

        if (line.ConvFactor > 0 && rate.ConvFactor != line.ConvFactor)
        {
            line.Warnings.Add($"Stored with conversion factor {Format(rate.ConvFactor)}, the currency is set up with {Format(line.ConvFactor)}.");
        }

        if (!string.IsNullOrWhiteSpace(rate.CTableNo) &&
            !string.Equals(rate.CTableNo, result.CTableNo, StringComparison.OrdinalIgnoreCase))
        {
            line.Warnings.Add($"Stored in currency table '{rate.CTableNo}', the company imports into '{result.CTableNo}'.");
        }
        else if (string.IsNullOrWhiteSpace(rate.CTableNo))
        {
            line.Warnings.Add("Stored without a currency table (entered manually or by an older import).");
        }

        if (!string.IsNullOrWhiteSpace(rate.RefCurrencyCode) &&
            !string.IsNullOrWhiteSpace(result.RefCurrencyCode) &&
            !string.Equals(rate.RefCurrencyCode, result.RefCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            line.Warnings.Add($"Reference currency {rate.RefCurrencyCode}, the company uses {result.RefCurrencyCode}.");
        }

        if (result.LatestValidFrom is { } newest && rate.ValidFrom < newest)
        {
            var behind = newest.DayNumber - rate.ValidFrom.DayNumber;
            line.Warnings.Add($"Newest rate is {behind} day(s) older than the company's newest rate ({newest:yyyy-MM-dd}).");
        }

        line.Status = line.Warnings.Count > 0 ? CompanyCurrencyCheckStatus.Warning : CompanyCurrencyCheckStatus.Ok;
    }

    private async Task<ImportHistoryEntry?> FindLastRunAsync(string company, string environment, CancellationToken cancellationToken)
    {
        try
        {
            var runs = await _historyStore.GetRecentAsync(company, HistoryRunsToScan, cancellationToken);
            return runs.FirstOrDefault(run => string.Equals(run.Environment, environment, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Currency check: cannot read the import history of {Company}.", company);
            return null;
        }
    }

    /// <summary>Today in the bank's time zone (rates carry the bank's publication date), UTC when unknown.</summary>
    private DateOnly Today(BankModuleDefinition? bank)
    {
        var now = _timeProvider.GetUtcNow();
        if (bank is not null)
        {
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(bank.PublicationTimeZoneId);
                return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // Fall through to UTC.
            }
        }

        return DateOnly.FromDateTime(now.UtcDateTime);
    }

    private static string Format(decimal value) => value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
}
