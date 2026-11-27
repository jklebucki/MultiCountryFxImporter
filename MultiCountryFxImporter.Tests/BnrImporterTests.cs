using System.Net;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class BnrImporterTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Today);

    private static (BnrImporter Importer, StubHttpHandler Http) Create()
    {
        var http = new StubHttpHandler();
        return (new BnrImporter(http.CreateClient("https://curs.bnr.ro/")), http);
    }

    [Fact]
    public void ParseRates_ReadsRatesDateAndMultiplier()
    {
        var rates = BnrImporter.ParseRates(BnrSamples.Current);

        Assert.Equal(5, rates.Count);
        Assert.All(rates, rate =>
        {
            Assert.Equal(new DateTime(2026, 11, 27), rate.Date);
            Assert.Equal("BNR", rate.Bank);
        });

        var eur = rates.Single(rate => rate.Currency == "EUR");
        Assert.Equal(5.3434m, eur.Rate);
        Assert.Equal(1m, eur.RateUnit);

        var huf = rates.Single(rate => rate.Currency == "HUF");
        Assert.Equal(1.4442m, huf.Rate);
        Assert.Equal(100m, huf.RateUnit);
    }

    [Fact]
    public void ParseRates_HtmlInsteadOfXml_ThrowsReadableFormatException()
    {
        // What the legacy www.bnr.ro URLs return since the BNR site rebuild (redirect to the home page).
        var ex = Assert.Throws<FormatException>(() => BnrImporter.ParseRates("<!doctype html><html><body>BNR</body></html>"));
        Assert.Contains("not valid XML", ex.Message);
    }

    [Fact]
    public void ParseRates_UnexpectedBaseCurrency_Throws()
    {
        var xml = BnrSamples.Current.Replace("<OrigCurrency>RON</OrigCurrency>", "<OrigCurrency>EUR</OrigCurrency>");
        Assert.Throws<FormatException>(() => BnrImporter.ParseRates(xml));
    }

    [Fact]
    public void ModuleDefinition_IsBnrWithRon()
    {
        var (importer, _) = Create();
        Assert.Equal("BNR", importer.ModuleDefinition.Code);
        Assert.Equal("RON", importer.ModuleDefinition.DefaultRefCurrencyCode);
    }

    [Fact]
    public async Task ImportAsync_WithoutDates_UsesCurrentFeedAndFiltersCurrencies()
    {
        var (importer, http) = Create();
        http.Respond("nbrfxrates.xml", BnrSamples.Current);

        var rates = (await importer.ImportAsync(null, null, "eur, huf")).ToList();

        Assert.Equal(new[] { "nbrfxrates.xml" }, http.RequestedPaths);
        Assert.Equal(new[] { "EUR", "HUF" }, rates.Select(rate => rate.Currency).OrderBy(code => code));
    }

    [Fact]
    public async Task ImportAsync_RecentDate_UsesTenDayFeed()
    {
        var (importer, http) = Create();
        var days = BnrSamples.Weekdays(Today.AddDays(-14), Today);
        http.Respond("nbrfxrates10days.xml", BnrSamples.Days(days));
        var target = days[^2];

        var rates = (await importer.ImportAsync(target.ToDateTime(TimeOnly.MinValue), target.ToDateTime(TimeOnly.MinValue), "EUR")).ToList();

        Assert.Equal(new[] { "nbrfxrates10days.xml" }, http.RequestedPaths);
        var rate = Assert.Single(rates);
        Assert.Equal(target.ToDateTime(TimeOnly.MinValue), rate.Date);
    }

    [Fact]
    public async Task ImportAsync_TenDayFeedDoesNotCoverStart_FallsBackToYearFile()
    {
        var (importer, http) = Create();
        var start = Today.AddDays(-10);
        http.Respond("nbrfxrates10days.xml", BnrSamples.Days(BnrSamples.Weekdays(Today.AddDays(-3), Today)));
        var yearDays = BnrSamples.Weekdays(start.AddDays(-30), Today);
        foreach (var year in yearDays.Select(day => day.Year).Distinct())
        {
            http.Respond($"files/xml/years/nbrfxrates{year}.xml", BnrSamples.Days(yearDays.Where(day => day.Year == year).ToArray()));
        }

        var rates = (await importer.ImportAsync(start.ToDateTime(TimeOnly.MinValue), Today.ToDateTime(TimeOnly.MinValue), "EUR")).ToList();

        Assert.Equal("nbrfxrates10days.xml", http.RequestedPaths[0]);
        Assert.Contains($"files/xml/years/nbrfxrates{Today.Year}.xml", http.RequestedPaths);
        Assert.Equal(BnrSamples.Weekdays(start, Today).Length, rates.Count);
    }

    [Fact]
    public async Task ImportAsync_OldDate_UsesOnlyThatYearFile()
    {
        var (importer, http) = Create();
        var year = Today.Year - 1;
        var target = BnrSamples.Weekdays(new DateOnly(year, 3, 10), new DateOnly(year, 3, 20))[0];
        http.Respond($"files/xml/years/nbrfxrates{year}.xml", BnrSamples.Days(BnrSamples.Weekdays(new DateOnly(year, 3, 1), new DateOnly(year, 3, 31))));

        var rates = (await importer.ImportAsync(target.ToDateTime(TimeOnly.MinValue), target.ToDateTime(TimeOnly.MinValue), "EUR,USD")).ToList();

        Assert.Equal(new[] { $"files/xml/years/nbrfxrates{year}.xml" }, http.RequestedPaths);
        Assert.Equal(2, rates.Count);
        Assert.All(rates, rate => Assert.Equal(target.ToDateTime(TimeOnly.MinValue), rate.Date));
    }

    [Fact]
    public async Task ImportAsync_RangeAcrossYearBoundary_ReadsBothYearFiles()
    {
        var (importer, http) = Create();
        var firstYear = Today.Year - 2;
        var start = new DateOnly(firstYear, 12, 29);
        var end = new DateOnly(firstYear + 1, 1, 7);
        http.Respond($"files/xml/years/nbrfxrates{firstYear}.xml", BnrSamples.Days(BnrSamples.Weekdays(new DateOnly(firstYear, 12, 1), new DateOnly(firstYear, 12, 31))));
        http.Respond($"files/xml/years/nbrfxrates{firstYear + 1}.xml", BnrSamples.Days(BnrSamples.Weekdays(new DateOnly(firstYear + 1, 1, 5), new DateOnly(firstYear + 1, 1, 31))));

        var rates = (await importer.ImportAsync(start.ToDateTime(TimeOnly.MinValue), end.ToDateTime(TimeOnly.MinValue), "EUR")).ToList();

        Assert.Equal(2, http.RequestedPaths.Count);
        var dates = rates.Select(rate => DateOnly.FromDateTime(rate.Date)).ToList();
        Assert.All(dates, date => Assert.InRange(date, start, end));
        Assert.Contains(new DateOnly(firstYear, 12, 31), dates);
        Assert.Contains(BnrSamples.Weekdays(new DateOnly(firstYear + 1, 1, 5), end)[0], dates);
    }

    [Fact]
    public async Task ImportAsync_Weekend_ReturnsNoRates()
    {
        var (importer, http) = Create();
        var year = Today.Year - 1;
        var sunday = new DateOnly(year, 6, 1);
        while (sunday.DayOfWeek != DayOfWeek.Sunday)
        {
            sunday = sunday.AddDays(1);
        }

        http.Respond($"files/xml/years/nbrfxrates{year}.xml", BnrSamples.Days(BnrSamples.Weekdays(new DateOnly(year, 6, 1), new DateOnly(year, 6, 30))));

        var rates = await importer.ImportAsync(sunday.ToDateTime(TimeOnly.MinValue), sunday.ToDateTime(TimeOnly.MinValue), "EUR");

        Assert.Empty(rates);
    }

    [Fact]
    public async Task ImportAsync_HttpError_Throws()
    {
        var (importer, http) = Create();
        http.Respond("nbrfxrates.xml", "boom", "text/plain", HttpStatusCode.InternalServerError);

        await Assert.ThrowsAsync<HttpRequestException>(() => importer.ImportAsync());
    }

    [Fact]
    public async Task ProbeAsync_ExpectedPublication_IsUp()
    {
        var (importer, http) = Create();
        var expected = BankProbe.ExpectedLatestPublication(importer.ModuleDefinition, DateTime.UtcNow);
        http.Respond("nbrfxrates.xml", BnrSamples.Days(expected));

        var result = await importer.ProbeAsync(CancellationToken.None);

        Assert.Equal(AvailabilityStatus.Up, result.Status);
        Assert.Equal(expected, result.LastPublicationDate);
    }

    [Fact]
    public async Task ProbeAsync_OldPublication_IsStale()
    {
        var (importer, http) = Create();
        var expected = BankProbe.ExpectedLatestPublication(importer.ModuleDefinition, DateTime.UtcNow);
        http.Respond("nbrfxrates.xml", BnrSamples.Days(expected.AddDays(-7)));

        var result = await importer.ProbeAsync(CancellationToken.None);

        Assert.Equal(AvailabilityStatus.Stale, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_ServerError_IsDown()
    {
        var (importer, http) = Create();
        http.Respond("nbrfxrates.xml", "boom", "text/plain", HttpStatusCode.ServiceUnavailable);

        var result = await importer.ProbeAsync(CancellationToken.None);

        Assert.Equal(AvailabilityStatus.Down, result.Status);
        Assert.NotNull(result.Message);
    }
}
