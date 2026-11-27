using Microsoft.Extensions.Logging.Abstractions;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class CurrencyRatesImportServiceTests
{
    private static readonly DateOnly Friday = new(2026, 11, 20);

    private readonly FakeConfigStore _config = new();
    private readonly FakeApiClient _ifs = new();
    private readonly FakeHistoryStore _history = new();
    private readonly FakeImporter _bnr = new("BNR", "RON", rateDecimals: 4);
    private readonly FakeImporter _mnb = new("MNB", "HUF");

    public CurrencyRatesImportServiceTests()
    {
        _config.File.IfsEnvironments = FakeConfigStore.StandardEnvironments();
        _config.File.CompanyProfiles.Add(new CompanyImportProfile
        {
            Company = "SRL",
            DisplayName = "Romanian SRL",
            BankModule = "BNR",
            CurrencyType = "1",
            DefaultDirectCurrencyRateRound = 4,
            Environments = new List<string> { "TEST", "PROD" }
        });
        _config.File.CompanyProfiles.Add(new CompanyImportProfile { Company = "KFT", BankModule = "MNB" });

        _ifs.Currencies = new List<CompanyCurrencyDefinition>
        {
            new() { CurrencyCode = "EUR", ConvFactor = 1, DecimalsInRate = 4 },
            new() { CurrencyCode = "USD", ConvFactor = 1 },
            new() { CurrencyCode = "HUF", ConvFactor = 1, DecimalsInRate = 6 },
            new() { CurrencyCode = "JPY", ConvFactor = 100 },
            new() { CurrencyCode = "RON", ConvFactor = 1 },
            new() { CurrencyCode = "XYZ", ConvFactor = 1 }
        };

        _bnr.Rates = new List<FxRate>
        {
            Rate("EUR", Friday, 5.3482m),
            Rate("USD", Friday, 4.8782m),
            Rate("HUF", Friday, 1.4341m, 100),
            Rate("JPY", Friday, 3.0695m, 100),
            Rate("EUR", Friday.AddDays(-1), 5.3400m)
        };
    }

    private static FxRate Rate(string currency, DateOnly date, decimal value, decimal unit = 1)
        => new() { Currency = currency, Date = date.ToDateTime(TimeOnly.MinValue), Rate = value, RateUnit = unit, Bank = "TEST" };

    private CurrencyRatesImportService CreateService()
        => new(_config, new CurrencyImporterResolver(new[] { _bnr, _mnb }), _ifs, _history, NullLogger<CurrencyRatesImportService>.Instance);

    private Task<ImportRunResult> RunAsync(Action<ImportRunRequest>? configure = null)
    {
        var request = new ImportRunRequest { Environment = "TEST", Company = "SRL", Mode = ImportMode.Date, From = Friday, To = Friday };
        configure?.Invoke(request);
        return CreateService().RunAsync(request, CancellationToken.None);
    }

    [Fact]
    public async Task Success_SendsOneRequestPerValidFromWithProfileSettings()
    {
        var result = await RunAsync();

        Assert.Equal(ImportRunStatus.Success, result.Status);
        Assert.Equal(ImportFailureKind.None, result.FailureKind);
        var (environment, request) = Assert.Single(_ifs.ImportRequests);
        Assert.Equal("TEST", environment);
        Assert.Equal("SRL", request.Company);
        Assert.Equal("1", request.CurrencyType);
        Assert.Equal("2026-11-20", request.ValidFrom); // the rate date as is – IFS applies its own date rules
        Assert.All(request.Rates, rate =>
        {
            Assert.Equal("RON", rate.RefCurrencyCode);
            Assert.Equal("BNR", rate.CTableNo);
            Assert.Equal(rate.CurrencyRate, rate.DirectCurrencyRate);
        });
        Assert.Equal(4, result.SuccessfulRates);
        Assert.Single(_history.Added);
    }

    [Fact]
    public async Task ReferenceCurrency_IsNeitherRequestedNorReportedMissing()
    {
        var result = await RunAsync();

        Assert.DoesNotContain("RON", _bnr.Calls.Single().Currencies!.Split(','));
        Assert.Equal(new[] { "XYZ" }, result.MissingCurrencies);
    }

    [Fact]
    public async Task RateIsRescaled_WhenBankUnitDiffersFromIfsConvFactor()
    {
        var result = await RunAsync(request => request.DryRun = true);

        var huf = result.Rates.Single(line => line.Currency == "HUF");
        Assert.Equal(1.4341m, huf.BankRate);
        Assert.Equal(100m, huf.BankUnit);
        Assert.Equal(1m, huf.ConvFactor);
        Assert.Equal(0.014341m, huf.Rate);
        Assert.Equal(6, huf.Round);

        var jpy = result.Rates.Single(line => line.Currency == "JPY");
        Assert.Equal(3.0695m, jpy.Rate);
        Assert.Equal(100m, jpy.ConvFactor);
        Assert.Equal(4, jpy.Round); // IFS has no decimals → profile default
    }

    [Fact]
    public async Task Decimals_IfsSettingWins_ThenProfileOverride_ThenBankDefault()
    {
        _config.File.CompanyProfiles[0].DefaultDirectCurrencyRateRound = null;
        _ifs.Currencies = new List<CompanyCurrencyDefinition>
        {
            new() { CurrencyCode = "EUR", ConvFactor = 1, DecimalsInRate = 6 },
            new() { CurrencyCode = "USD", ConvFactor = 1 }
        };

        var bankDefault = await RunAsync(request => request.DryRun = true);
        Assert.Equal(6, bankDefault.Rates.Single(line => line.Currency == "EUR").Round);
        Assert.Equal(4, bankDefault.Rates.Single(line => line.Currency == "USD").Round);

        _config.File.CompanyProfiles[0].DefaultDirectCurrencyRateRound = 3;
        var overridden = await RunAsync(request => request.DryRun = true);
        Assert.Equal(6, overridden.Rates.Single(line => line.Currency == "EUR").Round);
        Assert.Equal(3, overridden.Rates.Single(line => line.Currency == "USD").Round);
    }

    [Fact]
    public async Task ConvFactorMissingInIfs_UsesBankUnit()
    {
        _ifs.Currencies = new List<CompanyCurrencyDefinition> { new() { CurrencyCode = "HUF", ConvFactor = 0 } };

        var result = await RunAsync(request => request.DryRun = true);

        var huf = Assert.Single(result.Rates);
        Assert.Equal(100m, huf.ConvFactor);
        Assert.Equal(1.4341m, huf.Rate);
    }

    [Fact]
    public async Task ValidFrom_IsAlwaysTheRateDate_NoShifting()
    {
        var result = await RunAsync(request => request.Mode = ImportMode.Current);

        Assert.All(result.Rates, line => Assert.Equal(line.RateDate, line.ValidFrom));
        Assert.Equal("2026-11-20", _ifs.ImportRequests.Single(item => item.Request.ValidFrom == "2026-11-20").Request.ValidFrom);
        Assert.DoesNotContain(_ifs.ImportRequests, item => item.Request.ValidFrom == "2026-11-21");
    }

    [Fact]
    public async Task ProfileOverrides_RefCurrencyAndCurrencyTable()
    {
        _config.File.CompanyProfiles[0].RefCurrencyCode = "LEI";
        _config.File.CompanyProfiles[0].CTableNo = "RO1";
        _config.File.CompanyProfiles[0].CurrencyType = "4";

        await RunAsync();

        var request = _ifs.ImportRequests.Single().Request;
        Assert.Equal("4", request.CurrencyType);
        Assert.All(request.Rates, rate =>
        {
            Assert.Equal("LEI", rate.RefCurrencyCode);
            Assert.Equal("RO1", rate.CTableNo);
        });
    }

    [Fact]
    public async Task DryRun_DoesNotCallIfsImportNorWriteHistory()
    {
        var result = await RunAsync(request => request.DryRun = true);

        Assert.Equal(ImportRunStatus.Preview, result.Status);
        Assert.Empty(_ifs.ImportRequests);
        Assert.Empty(_history.Added);
        Assert.Equal(4, result.Rates.Count);
    }

    [Fact]
    public async Task CurrentMode_PassesNoDatesToBank()
    {
        var result = await RunAsync(request => request.Mode = ImportMode.Current);

        Assert.Equal(ImportRunStatus.Success, result.Status);
        var call = _bnr.Calls.Single();
        Assert.Null(call.Start);
        Assert.Null(call.End);
        Assert.Null(result.From);
    }

    [Fact]
    public async Task RangeMode_GroupsByValidFromAndFiltersOutsideRange()
    {
        _bnr.Rates.Add(Rate("EUR", Friday.AddDays(-10), 5.1m));

        var result = await RunAsync(request =>
        {
            request.Mode = ImportMode.Range;
            request.From = Friday.AddDays(-1);
            request.To = Friday;
        });

        Assert.Equal(2, _ifs.ImportRequests.Count);
        Assert.Equal(new[] { "2026-11-19", "2026-11-20" }, _ifs.ImportRequests.Select(item => item.Request.ValidFrom));
        Assert.DoesNotContain(result.Rates, line => line.RateDate < Friday.AddDays(-1));
    }

    [Fact]
    public async Task NoRatesForDate_IsNoData()
    {
        var sunday = Friday.AddDays(2);

        var result = await RunAsync(request => { request.From = sunday; request.To = sunday; });

        Assert.Equal(ImportRunStatus.NoData, result.Status);
        Assert.Contains("weekends", result.Message);
        Assert.Empty(_ifs.ImportRequests);
        Assert.Single(_history.Added);
    }

    [Fact]
    public async Task IfsReportsFailedRates_IsPartialSuccess()
    {
        _ifs.ImportBehaviour = request => new CurrencyRatesImportResponse
        {
            TotalRates = request.Rates.Count,
            SuccessfulRates = request.Rates.Count - 1,
            FailedRates = 1,
            Errors = new List<CurrencyRatesImportError> { new() { CurrencyCode = "JPY", Message = "rejected" } }
        };

        var result = await RunAsync();

        Assert.Equal(ImportRunStatus.PartialSuccess, result.Status);
        Assert.Equal(1, result.FailedRates);
        Assert.Equal("JPY", result.Dates.Single().Errors.Single().CurrencyCode);
    }

    [Fact]
    public async Task IfsThrowsForEveryDate_IsFailedAndRecorded()
    {
        _ifs.ImportBehaviour = _ => throw new HttpRequestException("IFS down");

        var result = await RunAsync();

        Assert.Equal(ImportRunStatus.Failed, result.Status);
        Assert.Equal(ImportFailureKind.IfsImport, result.FailureKind);
        Assert.Equal("IFS down", result.Message);
        Assert.Single(_history.Added);
    }

    [Fact]
    public async Task IfsThrowsForOneOfTwoDates_IsPartialSuccess()
    {
        _ifs.ImportBehaviour = request => request.ValidFrom == "2026-11-20"
            ? throw new HttpRequestException("timeout")
            : new CurrencyRatesImportResponse { TotalRates = request.Rates.Count, SuccessfulRates = request.Rates.Count };

        var result = await RunAsync(request => { request.Mode = ImportMode.Range; request.From = Friday.AddDays(-1); request.To = Friday; });

        Assert.Equal(ImportRunStatus.PartialSuccess, result.Status);
        Assert.Equal("timeout", result.Dates.Single(date => date.ValidFrom == new DateOnly(2026, 11, 20)).Error);
    }

    [Fact]
    public async Task BankFailure_IsBankSourceFailure()
    {
        _bnr.Error = new HttpRequestException("BNR unreachable");

        var result = await RunAsync();

        Assert.Equal(ImportFailureKind.BankSource, result.FailureKind);
        Assert.Contains("BNR unreachable", result.Message);
        Assert.Empty(_ifs.ImportRequests);
        Assert.Single(_history.Added);
    }

    [Fact]
    public async Task CompanyCurrenciesFailure_IsReported()
    {
        _ifs.CurrenciesError = new HttpRequestException("IFS 500");

        var result = await RunAsync();

        Assert.Equal(ImportFailureKind.CompanyCurrencies, result.FailureKind);
        Assert.Empty(_bnr.Calls);
    }

    [Fact]
    public async Task OnlyReferenceCurrencyInIfs_IsCompanyCurrenciesFailure()
    {
        _ifs.Currencies = new List<CompanyCurrencyDefinition> { new() { CurrencyCode = "RON", ConvFactor = 1 } };

        var result = await RunAsync();

        Assert.Equal(ImportFailureKind.CompanyCurrencies, result.FailureKind);
    }

    [Fact]
    public async Task CompanyWithoutProfile_IsValidationErrorWithoutSideEffects()
    {
        var result = await RunAsync(request => request.Company = "nope");

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
        Assert.Contains("no import profile", result.Message);
        Assert.Empty(_ifs.CurrencyRequests);
        Assert.Empty(_history.Added);
    }

    [Fact]
    public async Task CompanyCodeIsCaseInsensitive()
    {
        var result = await RunAsync(request => request.Company = "srl");

        Assert.Equal(ImportRunStatus.Success, result.Status);
        Assert.Equal("SRL", result.Company);
        Assert.Equal("BNR", result.BankModule);
    }

    [Fact]
    public async Task DisabledProfile_IsValidationError()
    {
        _config.File.CompanyProfiles[0].Enabled = false;

        var result = await RunAsync();

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
        Assert.Contains("disabled", result.Message);
    }

    [Fact]
    public async Task EnvironmentNotAllowedForCompany_IsValidationError()
    {
        var result = await RunAsync(request => request.Environment = "SZKOL");

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
        Assert.Empty(_ifs.CurrencyRequests);
    }

    [Fact]
    public async Task EmptyEnvironmentList_AllowsAnyEnvironment()
    {
        var result = await RunAsync(request => { request.Company = "KFT"; request.Environment = "SZKOL"; });

        Assert.NotEqual(ImportFailureKind.Validation, result.FailureKind);
    }

    [Theory]
    [InlineData("MNB", true)]
    [InlineData("bnr", false)]
    [InlineData(null, false)]
    public async Task ExpectedBankModule_MustMatchProfile(string? expectedBank, bool rejected)
    {
        var result = await RunAsync(request => { request.ExpectedBankModule = expectedBank; request.DryRun = true; });

        Assert.Equal(rejected, result.FailureKind == ImportFailureKind.Validation);
    }

    [Fact]
    public async Task UnknownEnvironment_IsValidationError()
    {
        var result = await RunAsync(request => request.Environment = "QA");

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
        Assert.Contains("not configured", result.Message);
        Assert.Empty(_ifs.CurrencyRequests);
    }

    [Fact]
    public async Task DisabledEnvironment_IsValidationError()
    {
        _config.File.IfsEnvironments.Single(env => env.Code == "TEST").Enabled = false;

        var result = await RunAsync();

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
        Assert.Contains("disabled", result.Message);
    }

    [Fact]
    public async Task EnvironmentCode_IsCanonicalised()
    {
        var result = await RunAsync(request => request.Environment = " test ");

        Assert.Equal(ImportRunStatus.Success, result.Status);
        Assert.Equal("TEST", result.Environment);
        Assert.Equal("TEST", _ifs.ImportRequests.Single().Environment);
    }

    [Fact]
    public async Task NoEnvironmentsConfigured_DoesNotBlockImports()
    {
        // e.g. the worker reading a file the API has not migrated yet
        _config.File.IfsEnvironments.Clear();

        var result = await RunAsync();

        Assert.Equal(ImportRunStatus.Success, result.Status);
    }

    [Fact]
    public async Task RangeLongerThanLimit_IsRejected()
    {
        var result = await RunAsync(request => { request.Mode = ImportMode.Range; request.From = Friday.AddDays(-40); request.To = Friday; });

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
        Assert.Empty(_bnr.Calls);
    }

    [Fact]
    public async Task FutureDate_IsRejected()
    {
        var tomorrow = DateOnly.FromDateTime(DateTime.Today).AddDays(1);

        var result = await RunAsync(request => { request.From = tomorrow; request.To = tomorrow; });

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
    }

    [Fact]
    public async Task ToBeforeFrom_IsRejected()
    {
        var result = await RunAsync(request => { request.Mode = ImportMode.Range; request.From = Friday; request.To = Friday.AddDays(-1); });

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
    }

    [Fact]
    public async Task DateModeWithoutDate_IsRejected()
    {
        var result = await RunAsync(request => { request.From = null; request.To = null; });

        Assert.Equal(ImportFailureKind.Validation, result.FailureKind);
    }
}
