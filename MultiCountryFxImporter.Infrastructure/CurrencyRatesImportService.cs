using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Infrastructure;

public sealed class CurrencyRatesImportService : ICurrencyRatesImportService
{
    public const int MaxRangeDays = 31;

    private readonly IImportConfigStore _configStore;
    private readonly ICurrencyImporterResolver _importerResolver;
    private readonly ICurrencyRatesApiClient _apiClient;
    private readonly IImportHistoryStore _historyStore;
    private readonly ILogger<CurrencyRatesImportService> _logger;

    public CurrencyRatesImportService(
        IImportConfigStore configStore,
        ICurrencyImporterResolver importerResolver,
        ICurrencyRatesApiClient apiClient,
        IImportHistoryStore historyStore,
        ILogger<CurrencyRatesImportService> logger)
    {
        _configStore = configStore;
        _importerResolver = importerResolver;
        _apiClient = apiClient;
        _historyStore = historyStore;
        _logger = logger;
    }

    public async Task<ImportRunResult> RunAsync(ImportRunRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ImportRunResult
        {
            Environment = (request.Environment ?? string.Empty).Trim(),
            Company = (request.Company ?? string.Empty).Trim().ToUpperInvariant(),
            Mode = request.Mode,
            From = request.Mode == ImportMode.Current ? null : request.From,
            To = request.Mode switch
            {
                ImportMode.Current => null,
                ImportMode.Date => request.From,
                _ => request.To
            },
            DryRun = request.DryRun,
            Trigger = request.Trigger,
            User = request.User,
            StartedAtUtc = DateTime.UtcNow
        };

        try
        {
            await ExecuteAsync(request, result, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected import failure for {Company} ({Environment}).", result.Company, result.Environment);
            Fail(result, ImportFailureKind.IfsImport, $"Unexpected error: {ex.Message}");
        }

        result.DurationMs = stopwatch.ElapsedMilliseconds;
        LogResult(result);

        if (!result.DryRun && result.FailureKind != ImportFailureKind.Validation)
        {
            try
            {
                result.HistoryId = await _historyStore.AddAsync(result, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to write import history for {Company} ({Environment}).", result.Company, result.Environment);
            }
        }

        return result;
    }

    private async Task ExecuteAsync(ImportRunRequest request, ImportRunResult result, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.Environment))
        {
            Fail(result, ImportFailureKind.Validation, "Environment is required.");
            return;
        }

        if (string.IsNullOrWhiteSpace(result.Company))
        {
            Fail(result, ImportFailureKind.Validation, "Company is required.");
            return;
        }

        var config = await _configStore.ReadAsync(cancellationToken);
        if (config.IfsEnvironments.Count > 0)
        {
            var environment = config.FindEnvironment(result.Environment);
            if (environment is null)
            {
                Fail(result, ImportFailureKind.Validation, config.FindEnvironment(result.Environment, includeDisabled: true) is null
                    ? $"IFS environment '{result.Environment}' is not configured."
                    : $"IFS environment '{result.Environment}' is disabled.");
                return;
            }

            result.Environment = environment.Code;
        }

        var profile = config.CompanyProfiles
            .FirstOrDefault(item => string.Equals(item.Company, result.Company, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            Fail(result, ImportFailureKind.Validation, $"Company '{result.Company}' has no import profile (no bank assigned).");
            return;
        }

        result.CompanyDisplayName = profile.DisplayName;
        result.BankModule = profile.BankModule;
        result.ValidFromPolicy = profile.ValidFromPolicy;

        if (!profile.Enabled)
        {
            Fail(result, ImportFailureKind.Validation, $"Import profile of company '{result.Company}' is disabled.");
            return;
        }

        if (profile.Environments.Count > 0 &&
            !profile.Environments.Any(env => string.Equals(env, result.Environment, StringComparison.OrdinalIgnoreCase)))
        {
            Fail(result, ImportFailureKind.Validation,
                $"Company '{result.Company}' is not enabled for environment '{result.Environment}' (allowed: {string.Join(", ", profile.Environments)}).");
            return;
        }

        if (!string.IsNullOrWhiteSpace(request.ExpectedBankModule) &&
            !string.Equals(BankModuleCatalog.NormalizeCode(request.ExpectedBankModule), profile.BankModule, StringComparison.OrdinalIgnoreCase))
        {
            Fail(result, ImportFailureKind.Validation,
                $"Company '{result.Company}' is assigned to bank '{profile.BankModule}', not '{BankModuleCatalog.NormalizeCode(request.ExpectedBankModule)}'.");
            return;
        }

        IBankCurrencyImporter importer;
        try
        {
            importer = _importerResolver.Resolve(profile.BankModule);
        }
        catch (KeyNotFoundException ex)
        {
            Fail(result, ImportFailureKind.Validation, ex.Message);
            return;
        }

        var definition = importer.ModuleDefinition;
        result.BankDisplayName = definition.DisplayName;

        var dateError = ValidateDates(result);
        if (dateError is not null)
        {
            Fail(result, ImportFailureKind.Validation, dateError);
            return;
        }

        var refCurrencyCode = profile.RefCurrencyCode ?? definition.DefaultRefCurrencyCode;
        var cTableNo = profile.CTableNo ?? definition.Code;
        result.RefCurrencyCode = refCurrencyCode;

        IReadOnlyList<CompanyCurrencyDefinition> companyCurrencies;
        try
        {
            companyCurrencies = await _apiClient.GetCompanyCurrenciesAsync(result.Environment, result.Company, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Failed to load company currencies for {Company} ({Environment}).", result.Company, result.Environment);
            Fail(result, ImportFailureKind.CompanyCurrencies, $"Failed to load company currencies from IFS: {ex.Message}");
            return;
        }

        // The reference currency itself (e.g. RON for a BNR company) is never published as a rate.
        var currencyMap = companyCurrencies
            .Where(item => !string.IsNullOrWhiteSpace(item.CurrencyCode))
            .Where(item => !string.Equals(item.CurrencyCode.Trim(), refCurrencyCode, StringComparison.OrdinalIgnoreCase))
            .GroupBy(item => item.CurrencyCode.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        if (currencyMap.Count == 0)
        {
            Fail(result, ImportFailureKind.CompanyCurrencies, $"IFS returned no currencies (other than {refCurrencyCode}) for company '{result.Company}'.");
            return;
        }

        IEnumerable<FxRate> fetched;
        try
        {
            var currencyNames = string.Join(",", currencyMap.Keys);
            fetched = result.Mode == ImportMode.Current
                ? await importer.ImportAsync(null, null, currencyNames)
                : await importer.ImportAsync(ToDateTime(result.From), ToDateTime(result.To), currencyNames);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Failed to fetch rates from {BankModule}.", definition.Code);
            Fail(result, ImportFailureKind.BankSource, $"Failed to fetch rates from {definition.Code}: {ex.Message}");
            return;
        }

        var rates = fetched
            .Where(rate => currencyMap.ContainsKey(rate.Currency))
            .Where(rate => result.Mode == ImportMode.Current ||
                           (DateOnly.FromDateTime(rate.Date) >= result.From!.Value && DateOnly.FromDateTime(rate.Date) <= result.To!.Value))
            .ToList();

        result.Rates = rates
            .Select(rate => BuildLine(rate, currencyMap[rate.Currency], profile, definition))
            // When two rate dates map to the same ValidFrom keep the newest rate.
            .GroupBy(line => (line.Currency, line.ValidFrom))
            .Select(group => group.OrderByDescending(line => line.RateDate).First())
            .OrderBy(line => line.ValidFrom)
            .ThenBy(line => line.Currency, StringComparer.OrdinalIgnoreCase)
            .ToList();

        result.MissingCurrencies = currencyMap.Keys
            .Except(result.Rates.Select(line => line.Currency), StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (result.Rates.Count == 0)
        {
            result.Status = ImportRunStatus.NoData;
            result.Message = result.Mode == ImportMode.Current
                ? $"{definition.Code} returned no rates for the company currencies."
                : $"{definition.Code} has no rates for {FormatPeriod(result)} (no publication on weekends and bank holidays).";
            return;
        }

        if (result.DryRun)
        {
            result.Status = ImportRunStatus.Preview;
            result.TotalRates = result.Rates.Count;
            result.Message = $"Preview: {result.Rates.Count} rates for {result.Rates.Select(line => line.ValidFrom).Distinct().Count()} day(s); nothing sent to IFS.";
            return;
        }

        foreach (var group in result.Rates.GroupBy(line => line.ValidFrom))
        {
            var importRequest = new CurrencyRatesImportRequest
            {
                Company = result.Company,
                CurrencyType = profile.CurrencyType,
                ValidFrom = group.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Rates = group.Select(line => new CurrencyRatesImportRate
                {
                    CurrencyCode = line.Currency,
                    CurrencyRate = line.Rate,
                    ConvFactor = line.ConvFactor,
                    RefCurrencyCode = refCurrencyCode,
                    DirectCurrencyRate = line.Rate,
                    DirectCurrencyRateRound = line.Round,
                    CTableNo = cTableNo
                }).ToList()
            };

            var dateResult = new ImportDateResult { ValidFrom = group.Key, Total = importRequest.Rates.Count };
            try
            {
                var response = await _apiClient.ImportRatesAsync(result.Environment, importRequest, cancellationToken);
                dateResult.Total = response.TotalRates > 0 ? response.TotalRates : importRequest.Rates.Count;
                dateResult.Successful = response.SuccessfulRates;
                dateResult.Messages = response.Messages;

                // IFS does not overwrite rates: an existing rate comes back as 409 / FND_RECORD_EXIST.
                // That is "already imported", not a failure.
                var existing = response.Errors.Where(IsAlreadyExists).ToList();
                dateResult.AlreadyExistingCurrencies = existing
                    .Select(error => error.CurrencyCode)
                    .Where(code => !string.IsNullOrWhiteSpace(code))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                dateResult.AlreadyExisting = Math.Max(existing.Count, dateResult.AlreadyExistingCurrencies.Count);
                dateResult.Errors = response.Errors.Where(error => !IsAlreadyExists(error)).ToList();
                dateResult.Failed = Math.Max(0, response.FailedRates - dateResult.AlreadyExisting);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "IFS import failed for {Company} on {Date} ({Environment}).", result.Company, importRequest.ValidFrom, result.Environment);
                dateResult.Failed = importRequest.Rates.Count;
                dateResult.Error = ex.Message;
            }

            result.Dates.Add(dateResult);
        }

        result.TotalRates = result.Dates.Sum(date => date.Total);
        result.SuccessfulRates = result.Dates.Sum(date => date.Successful);
        result.FailedRates = result.Dates.Sum(date => date.Failed);
        result.AlreadyExistingRates = result.Dates.Sum(date => date.AlreadyExisting);
        var existingNote = result.AlreadyExistingRates > 0
            ? $" {result.AlreadyExistingRates} already in IFS (not overwritten)."
            : string.Empty;

        if (result.SuccessfulRates == 0 && result.AlreadyExistingRates == 0 && result.FailedRates > 0)
        {
            result.Status = ImportRunStatus.Failed;
            result.FailureKind = ImportFailureKind.IfsImport;
            result.Message = result.Dates.Select(date => date.Error).FirstOrDefault(error => error is not null)
                ?? result.Dates.SelectMany(date => date.Errors).Select(error => error.Message).FirstOrDefault()
                ?? "IFS rejected all rates.";
        }
        else if (result.FailedRates > 0)
        {
            result.Status = ImportRunStatus.PartialSuccess;
            result.Message = $"{result.FailedRates} of {result.TotalRates} rates failed in IFS.{existingNote}";
        }
        else if (result.SuccessfulRates == 0 && result.AlreadyExistingRates > 0)
        {
            result.Status = ImportRunStatus.Success;
            result.Message = $"All {result.AlreadyExistingRates} rates are already in IFS for {result.Dates.Count} day(s); nothing changed.";
        }
        else
        {
            result.Status = ImportRunStatus.Success;
            result.Message = $"{result.SuccessfulRates} rates imported for {result.Dates.Count} day(s).{existingNote}";
        }
    }

    /// <summary>IFS answer for a currency rate that already exists for the date (it is never overwritten).</summary>
    internal static bool IsAlreadyExists(CurrencyRatesImportError error)
    {
        var message = error.Message ?? string.Empty;
        return message.Contains("FND_RECORD_EXIST", StringComparison.OrdinalIgnoreCase)
               || message.Contains("ORA-20112", StringComparison.OrdinalIgnoreCase)
               || message.Contains("already exists", StringComparison.OrdinalIgnoreCase)
               || message.Contains("409 (Conflict)", StringComparison.OrdinalIgnoreCase);
    }

    private static ImportRateLine BuildLine(
        FxRate rate,
        CompanyCurrencyDefinition definition,
        CompanyImportProfile profile,
        BankModuleDefinition bank)
    {
        var bankUnit = rate.RateUnit > 0 ? rate.RateUnit : 1m;
        var convFactor = definition.ConvFactor > 0 ? definition.ConvFactor : bankUnit;
        // Banks quote some currencies per 100 units (e.g. HUF/JPY); rescale when IFS uses a different factor.
        var rateForIfs = convFactor == bankUnit ? rate.Rate : rate.Rate / bankUnit * convFactor;
        var rateDate = DateOnly.FromDateTime(rate.Date);

        return new ImportRateLine
        {
            Currency = rate.Currency.ToUpperInvariant(),
            RateDate = rateDate,
            ValidFrom = profile.ValidFromPolicy == ValidFromPolicy.NextDay ? rateDate.AddDays(1) : rateDate,
            BankRate = rate.Rate,
            BankUnit = bankUnit,
            Rate = rateForIfs,
            ConvFactor = convFactor,
            // IFS currency setting first, then the company override, then the bank's published precision.
            Round = definition.DecimalsInRate ?? profile.DefaultDirectCurrencyRateRound ?? bank.RateDecimals
        };
    }

    private static string? ValidateDates(ImportRunResult result)
    {
        if (result.Mode == ImportMode.Current)
        {
            return null;
        }

        if (result.From is null || result.To is null)
        {
            return result.Mode == ImportMode.Date ? "Date is required." : "From and To dates are required.";
        }

        if (result.To < result.From)
        {
            return "To date must not be earlier than From date.";
        }

        var today = DateOnly.FromDateTime(DateTime.Today);
        if (result.To > today)
        {
            return "Dates in the future are not allowed.";
        }

        if (result.To.Value.DayNumber - result.From.Value.DayNumber + 1 > MaxRangeDays)
        {
            return $"Date range must not exceed {MaxRangeDays} days.";
        }

        return null;
    }

    private static void Fail(ImportRunResult result, ImportFailureKind kind, string message)
    {
        result.Status = ImportRunStatus.Failed;
        result.FailureKind = kind;
        result.Message = message;
    }

    private static DateTime? ToDateTime(DateOnly? date) => date?.ToDateTime(TimeOnly.MinValue);

    private static string FormatPeriod(ImportRunResult result)
        => result.From == result.To
            ? $"{result.From:yyyy-MM-dd}"
            : $"{result.From:yyyy-MM-dd} – {result.To:yyyy-MM-dd}";

    private void LogResult(ImportRunResult result)
    {
        var level = result.Status switch
        {
            ImportRunStatus.Failed => LogLevel.Error,
            ImportRunStatus.PartialSuccess or ImportRunStatus.NoData => LogLevel.Warning,
            _ => LogLevel.Information
        };

        _logger.Log(
            level,
            "Import {Trigger} {Mode} {Company} ({Environment}, {BankModule}) -> {Status}: {Message} Total={Total} Success={Success} Existing={Existing} Failed={Failed} Missing=[{Missing}] in {DurationMs} ms.",
            result.Trigger,
            result.Mode,
            result.Company,
            result.Environment,
            result.BankModule,
            result.Status,
            result.Message,
            result.TotalRates,
            result.SuccessfulRates,
            result.AlreadyExistingRates,
            result.FailedRates,
            string.Join(", ", result.MissingCurrencies),
            result.DurationMs);

        foreach (var date in result.Dates)
        {
            foreach (var error in date.Errors)
            {
                _logger.LogWarning("IFS import error {Company} {Date} {Currency}: {Message}", result.Company, date.ValidFrom, error.CurrencyCode, error.Message);
            }

            if (date.Messages.Count > 0)
            {
                _logger.LogInformation("IFS import messages {Company} {Date}: {Messages}", result.Company, date.ValidFrom, string.Join(" | ", date.Messages));
            }
        }
    }
}
