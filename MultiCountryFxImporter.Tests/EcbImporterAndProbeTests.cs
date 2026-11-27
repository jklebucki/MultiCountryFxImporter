using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class EcbImporterTests
{
    private const string Csv =
        "KEY,FREQ,CURRENCY,CURRENCY_DENOM,EXR_TYPE,EXR_SUFFIX,TIME_PERIOD,OBS_VALUE,OBS_STATUS\n" +
        "EXR.D.CHF.EUR.SP00.A,D,CHF,EUR,SP00,A,2026-11-26,0.9321,A\n" +
        "EXR.D.USD.EUR.SP00.A,D,USD,EUR,SP00,A,2026-11-26,1.0962,A\n";

    [Fact]
    public async Task ImportAsync_Latest_BuildsSdmxQueryAndParsesCsv()
    {
        var http = new StubHttpHandler()
            .Respond("service/data/EXR/D.CHF+USD.EUR.SP00.A?format=csvdata&lastNObservations=1", Csv, "text/csv");
        var importer = new EcbImporter(http.CreateClient("https://data-api.ecb.europa.eu/"));

        var rates = (await importer.ImportAsync(null, null, "usd,CHF")).ToList();

        Assert.Equal(2, rates.Count);
        var usd = rates.Single(rate => rate.Currency == "USD");
        Assert.Equal(1.0962m, usd.Rate);
        Assert.Equal(1m, usd.RateUnit);
        Assert.Equal(new DateTime(2026, 11, 26), usd.Date);
        Assert.Equal("EUR", importer.ModuleDefinition.DefaultRefCurrencyCode);
    }

    [Fact]
    public async Task ImportAsync_Date_UsesStartAndEndPeriod()
    {
        var http = new StubHttpHandler()
            .Respond("service/data/EXR/D.USD.EUR.SP00.A?format=csvdata&startPeriod=2026-11-26&endPeriod=2026-11-26", Csv, "text/csv");
        var importer = new EcbImporter(http.CreateClient("https://data-api.ecb.europa.eu/"));

        var rates = await importer.ImportAsync(new DateTime(2026, 11, 26), new DateTime(2026, 11, 26), "USD");

        Assert.NotEmpty(rates);
    }
}

public class BankDecimalsTests
{
    // Measured on the live feeds (Oct–Nov 2026): MNB 2 decimals (sometimes zero-padded to 5),
    // ECB 5 significant digits (GBP 0.87055 → 5 decimals), BNR always 4.
    [Fact]
    public void BanksPublishTheirOwnPrecision()
    {
        Assert.Equal(2, new MnbImporter(new MultiCountryFxImporter.MnbClient.MNBArfolyamServiceSoapClient()).ModuleDefinition.RateDecimals);
        Assert.Equal(5, new EcbImporter(new HttpClient()).ModuleDefinition.RateDecimals);
        Assert.Equal(4, new BnrImporter(new HttpClient()).ModuleDefinition.RateDecimals);
    }
}

public class PublicationScheduleTests
{
    private static readonly TimeZoneInfo Warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

    [Theory]
    // Winter and summer: Budapest/Frankfurt = Warsaw time, Bucharest = Warsaw + 1 h.
    [InlineData("MNB", "2026-11-27", "12:00", "12:10")]
    [InlineData("ECB", "2026-11-27", "16:00", "16:10")]
    [InlineData("BNR", "2026-11-27", "12:00", "12:10")]
    [InlineData("BNR", "2026-07-15", "12:00", "12:10")]
    public void ServerInWarsaw(string bankCode, string date, string publication, string suggested)
    {
        var bank = Bank(bankCode);
        var day = DateOnly.Parse(date);

        Assert.Equal(TimeOnly.Parse(publication), PublicationSchedule.PublicationTimeIn(bank, day, Warsaw));
        Assert.Equal(TimeOnly.Parse(suggested), PublicationSchedule.SuggestedRunTime(bank, day, Warsaw));
    }

    [Theory]
    // A server running in UTC (common on Linux) must schedule earlier, and the offset changes with DST.
    [InlineData("MNB", "2026-11-27", "11:10")]
    [InlineData("MNB", "2026-07-15", "10:10")]
    [InlineData("BNR", "2026-11-27", "11:10")]
    [InlineData("ECB", "2026-07-15", "14:10")]
    public void ServerInUtc(string bankCode, string date, string suggested)
        => Assert.Equal(TimeOnly.Parse(suggested), PublicationSchedule.SuggestedRunTime(Bank(bankCode), DateOnly.Parse(date), TimeZoneInfo.Utc));

    private static BankModuleDefinition Bank(string code) => code switch
    {
        "MNB" => new MnbImporter(new MultiCountryFxImporter.MnbClient.MNBArfolyamServiceSoapClient()).ModuleDefinition,
        "ECB" => new EcbImporter(new HttpClient()).ModuleDefinition,
        _ => new BnrImporter(new HttpClient()).ModuleDefinition
    };
}

public class BankProbeTests
{
    private static readonly BankModuleDefinition Bnr = new()
    {
        Code = "BNR",
        PublicationTime = new TimeOnly(13, 0),
        PublicationTimeZoneId = "Europe/Bucharest"
    };

    [Theory]
    // Wednesday 14:00 Bucharest (UTC+2 in winter): today's rates are out.
    [InlineData("2026-11-25T12:00:00Z", "2026-11-25")]
    // Wednesday 12:00 Bucharest: not yet published, expect Tuesday.
    [InlineData("2026-11-25T10:00:00Z", "2026-11-24")]
    // Saturday and Sunday: expect Friday.
    [InlineData("2026-11-28T12:00:00Z", "2026-11-27")]
    [InlineData("2026-11-29T20:00:00Z", "2026-11-27")]
    // Monday morning: still Friday.
    [InlineData("2026-11-30T08:00:00Z", "2026-11-27")]
    // Summer time (UTC+3): 13:30 Bucharest is 10:30 UTC.
    [InlineData("2026-06-17T10:30:00Z", "2026-06-17")]
    [InlineData("2026-06-17T09:30:00Z", "2026-06-16")]
    public void ExpectedLatestPublication_RespectsPublicationTimeAndWeekends(string nowUtc, string expected)
    {
        var now = DateTime.Parse(nowUtc, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal(DateOnly.Parse(expected), BankProbe.ExpectedLatestPublication(Bnr, now));
    }

    [Fact]
    public async Task RunAsync_ExceptionMeansDown()
    {
        var result = await BankProbe.RunAsync(Bnr, _ => throw new HttpRequestException("connection refused"), CancellationToken.None);

        Assert.Equal(AvailabilityStatus.Down, result.Status);
        Assert.Equal("connection refused", result.Message);
    }

    [Fact]
    public async Task RunAsync_NoRatesMeansDown()
    {
        var result = await BankProbe.RunAsync(Bnr, _ => Task.FromResult<DateOnly?>(null), CancellationToken.None);
        Assert.Equal(AvailabilityStatus.Down, result.Status);
    }
}
