using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class CompanyCurrencyCheckServiceTests
{
    /// <summary>Saturday 28.11.2026, 10:00 UTC (11:00 in Warsaw, the fake bank's time zone).</summary>
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Friday = new(2026, 11, 27);

    private readonly FakeConfigStore _config = new();
    private readonly FakeApiClient _ifs = new();
    private readonly FakeHistoryStore _history = new();
    private readonly FakeImporter _bnr = new("BNR", "RON");

    public CompanyCurrencyCheckServiceTests()
    {
        _config.File.IfsEnvironments = FakeConfigStore.StandardEnvironments();
        _config.File.CompanyProfiles.Add(new CompanyImportProfile
        {
            Company = "SRL",
            DisplayName = "Romanian SRL",
            BankModule = "BNR",
            CurrencyType = "1",
            Environments = new List<string> { "TEST", "PROD" }
        });
        _ifs.Currencies = new List<CompanyCurrencyDefinition>
        {
            new() { CurrencyCode = "EUR", ConvFactor = 1, DecimalsInRate = 4, Description = "Euro", Inverted = true },
            new() { CurrencyCode = "CHF", ConvFactor = 100, DecimalsInRate = 2 },
            new() { CurrencyCode = "RON", ConvFactor = 1 }
        };
    }

    private CompanyCurrencyCheckService CreateService()
        => new(_config, new CurrencyImporterResolver(new[] { _bnr }), _ifs, _history,
            NullLogger<CompanyCurrencyCheckService>.Instance, new FixedTimeProvider(Now));

    private void Store(string currency, DateOnly day, decimal rate, decimal convFactor = 1, string? table = "BNR", string? reference = "RON")
        => _ifs.StoredRates[(currency, day)] = new IfsCurrencyRate
        {
            CurrencyCode = currency,
            ValidFrom = day,
            CurrencyRate = rate,
            ConvFactor = convFactor,
            CTableNo = table,
            RefCurrencyCode = reference
        };

    [Fact]
    public async Task FindsTheNewestRateOfEachCurrencyAndSkipsTheReferenceCurrency()
    {
        Store("EUR", Friday, 5.3434m);
        Store("EUR", Friday.AddDays(-1), 5.3431m);
        Store("CHF", Friday, 583.34m, 100);

        var result = await CreateService().CheckAsync("srl", "test", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("TEST", result!.Environment);
        Assert.Equal("RON", result.RefCurrencyCode);
        Assert.Equal("BNR", result.CTableNo);
        Assert.True(result.EnvironmentAllowed);
        Assert.Equal(new DateOnly(2026, 11, 28), result.SearchedUntil);
        Assert.Equal(Friday, result.LatestValidFrom);

        var eur = result.Currencies.Single(line => line.CurrencyCode == "EUR");
        Assert.Equal(CompanyCurrencyCheckStatus.Ok, eur.Status);
        Assert.Equal(5.3434m, eur.LatestRate!.CurrencyRate);
        Assert.Equal("Euro", eur.Description);
        Assert.True(eur.Inverted);

        var chf = result.Currencies.Single(line => line.CurrencyCode == "CHF");
        Assert.Equal(CompanyCurrencyCheckStatus.Ok, chf.Status);
        Assert.Equal(5.8334m, chf.RatePerUnit);

        Assert.Equal(CompanyCurrencyCheckStatus.Reference, result.Currencies.Single(line => line.CurrencyCode == "RON").Status);
        Assert.DoesNotContain(_ifs.RateRequests, request => request.Currency == "RON");
        // Saturday (miss) then Friday (hit): the walk stops at the first stored rate.
        Assert.Equal(2, _ifs.RateRequests.Count(request => request.Currency == "EUR"));
        Assert.All(_ifs.RateRequests, request => Assert.Equal(("TEST", "SRL", "1"), (request.Environment, request.Company, request.CurrencyType)));
    }

    [Fact]
    public async Task CurrencyWithoutRatesInTheLookbackWindowIsMissing()
    {
        Store("EUR", Friday, 5.3434m);

        var result = await CreateService().CheckAsync("SRL", "TEST", CancellationToken.None);

        var chf = result!.Currencies.Single(line => line.CurrencyCode == "CHF");
        Assert.Equal(CompanyCurrencyCheckStatus.Missing, chf.Status);
        Assert.Null(chf.LatestRate);
        Assert.Equal(CompanyCurrencyCheckService.LookbackDays, _ifs.RateRequests.Count(request => request.Currency == "CHF"));
        Assert.Equal(Now.Date.AddDays(1 - CompanyCurrencyCheckService.LookbackDays),
            _ifs.RateRequests.Where(request => request.Currency == "CHF").Min(request => request.ValidFrom).ToDateTime(TimeOnly.MinValue));
    }

    [Fact]
    public async Task WarnsAboutFactorTableReferenceAndStaleRates()
    {
        Store("EUR", Friday, 5.3434m);
        // An old manual entry: rate per 1 unit with factor 1, no table, two days behind.
        Store("CHF", Friday.AddDays(-2), 5.83m, convFactor: 1, table: null);

        var result = await CreateService().CheckAsync("SRL", "TEST", CancellationToken.None);

        var chf = result!.Currencies.Single(line => line.CurrencyCode == "CHF");
        Assert.Equal(CompanyCurrencyCheckStatus.Warning, chf.Status);
        Assert.Contains(chf.Warnings, warning => warning.Contains("conversion factor 1") && warning.Contains("100"));
        Assert.Contains(chf.Warnings, warning => warning.Contains("without a currency table"));
        Assert.Contains(chf.Warnings, warning => warning.Contains("2 day(s) older"));

        Store("CHF", Friday, 583.34m, 100, table: "ECB", reference: "EUR");
        result = await CreateService().CheckAsync("SRL", "TEST", CancellationToken.None);
        chf = result!.Currencies.Single(line => line.CurrencyCode == "CHF");
        Assert.Contains(chf.Warnings, warning => warning.Contains("'ECB'") && warning.Contains("'BNR'"));
        Assert.Contains(chf.Warnings, warning => warning.Contains("Reference currency EUR"));
    }

    [Fact]
    public async Task RateLookupErrorIsReportedPerCurrency()
    {
        Store("EUR", Friday, 5.3434m);
        _ifs.FailingRateCurrencies.Add("CHF");

        var result = await CreateService().CheckAsync("SRL", "TEST", CancellationToken.None);

        Assert.Null(result!.Error);
        var chf = result.Currencies.Single(line => line.CurrencyCode == "CHF");
        Assert.Equal(CompanyCurrencyCheckStatus.Error, chf.Status);
        Assert.Contains("500", chf.Error);
        Assert.Equal(CompanyCurrencyCheckStatus.Ok, result.Currencies.Single(line => line.CurrencyCode == "EUR").Status);
    }

    [Fact]
    public async Task CurrencyListFailureKeepsProfileAndLastRun()
    {
        _ifs.CurrenciesError = new HttpRequestException("connection refused");
        _history.Recent.Add(new ImportHistoryEntry { Id = 9, Company = "SRL", Environment = "PROD", Status = ImportRunStatus.Failed });
        _history.Recent.Add(new ImportHistoryEntry { Id = 8, Company = "SRL", Environment = "TEST", Status = ImportRunStatus.Success, TotalRates = 15 });

        var result = await CreateService().CheckAsync("SRL", "TEST", CancellationToken.None);

        Assert.Contains("connection refused", result!.Error);
        Assert.Empty(result.Currencies);
        Assert.Equal(8, result.LastRun!.Id);
        Assert.Empty(_ifs.RateRequests);
    }

    [Fact]
    public async Task EnvironmentOutsideTheProfileIsFlagged()
    {
        var result = await CreateService().CheckAsync("SRL", "SZKOL", CancellationToken.None);

        Assert.False(result!.EnvironmentAllowed);
        Assert.True(result.ProfileEnabled);
    }

    [Theory]
    [InlineData("XYZ", "TEST")]
    [InlineData("SRL", "QA")]
    public async Task UnknownCompanyOrEnvironmentReturnsNull(string company, string environment)
    {
        Assert.Null(await CreateService().CheckAsync(company, environment, CancellationToken.None));
        Assert.Empty(_ifs.CurrencyRequests);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}

public class CurrencyRatesApiClientRateTests
{
    private readonly FakeConfigStore _config = new();

    public CurrencyRatesApiClientRateTests()
    {
        _config.File.IfsEnvironments.Add(new IfsEnvironmentDefinition
        {
            Code = "TEST",
            Connection = new IfsConnectionSettings { BaseUrl = "http://bridge:5144", RemoteEnvironment = "TEST01" }
        });
    }

    private CurrencyRatesApiClient CreateClient(RecordingHandler handler)
        => new(new HttpClient(handler), _config, new FakeSecretProtector(), new IfsAccessTokenCache());

    [Fact]
    public async Task GetRate_ReadsTheStoredRate()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(
            "{\"@odata.etag\":\"W/x\",\"company\":\"SRL\",\"currencyType\":\"1\",\"currencyCode\":\"CHF\",\"validFrom\":\"2026-11-27\"," +
            "\"currencyRate\":583.34,\"convFactor\":100,\"refCurrencyCode\":\"RON\",\"directCurrencyRate\":5.8334,\"cTableNo\":\"BNR\"}"));

        var rate = await CreateClient(handler).GetRateAsync("TEST", "SRL", "1", "CHF", new DateOnly(2026, 11, 27), CancellationToken.None);

        Assert.Equal("http://bridge:5144/api/CurrencyRates/get/SRL/1/CHF/2026-11-27/TEST01", handler.Requests.Single().Url);
        Assert.Equal(new DateOnly(2026, 11, 27), rate!.ValidFrom);
        Assert.Equal(583.34m, rate.CurrencyRate);
        Assert.Equal(100m, rate.ConvFactor);
        Assert.Equal("BNR", rate.CTableNo);
    }

    [Fact]
    public async Task GetRate_NotFoundIsNull()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("{\"message\":\"not found\"}", HttpStatusCode.NotFound));

        Assert.Null(await CreateClient(handler).GetRateAsync("TEST", "SRL", "1", "ARS", new DateOnly(2026, 11, 27), CancellationToken.None));
    }

    [Fact]
    public async Task GetRate_ServerErrorThrows()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("{\"message\":\"boom\"}", HttpStatusCode.InternalServerError));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            CreateClient(handler).GetRateAsync("TEST", "SRL", "1", "EUR", new DateOnly(2026, 11, 27), CancellationToken.None));
        Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
    }

    [Theory]
    [InlineData("\"TRUE\"", true)]
    [InlineData("\"FALSE\"", false)]
    [InlineData("true", true)]
    [InlineData("null", false)]
    [InlineData("\"weird\"", false)]
    public async Task CurrencyList_ReadsIfsFlagsLeniently(string inverted, bool expected)
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(
            $"[{{\"currencyCode\":\"EUR\",\"convFactor\":1,\"description\":\"Euro\",\"decimalsInRate\":4,\"inverted\":{inverted}}}]"));

        var currency = (await CreateClient(handler).GetCompanyCurrenciesAsync("TEST", "BEL", CancellationToken.None)).Single();

        Assert.Equal(expected, currency.Inverted);
        Assert.Equal("Euro", currency.Description);
    }
}
