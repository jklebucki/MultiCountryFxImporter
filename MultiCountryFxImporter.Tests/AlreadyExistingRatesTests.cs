using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;
using MultiCountryFxImporter.Tests.Fakes;

namespace MultiCountryFxImporter.Tests;

public class AlreadyExistingRatesTests
{
    // Exactly what AJKCloudBridge returned for SRL/TEST on 2026-11-27 when the rate was already in IFS.
    private const string ExistsMessage =
        "Request failed: Response status code does not indicate success: 409 (Conflict).. Response: " +
        "{\"error\":{\"code\":\"DB_OBJECT_EXIST\",\"message\":\"Resource already in use.\",\"details\":[{\"code\":20112," +
        "\"message\":\"ORA-20112: CurrencyRate.FND_RECORD_EXIST: The Currency Rate already exists.\"}]}}";

    private static readonly DateOnly Friday = new(2026, 11, 20);

    private readonly FakeConfigStore _config = new();
    private readonly FakeApiClient _ifs = new();
    private readonly FakeHistoryStore _history = new();
    private readonly FakeImporter _bnr = new("BNR", "RON");

    public AlreadyExistingRatesTests()
    {
        _config.File.IfsEnvironments = FakeConfigStore.StandardEnvironments();
        _config.File.CompanyProfiles.Add(new CompanyImportProfile { Company = "SRL", BankModule = "BNR", ValidFromPolicy = ValidFromPolicy.NextDay });
        _ifs.Currencies = new() { new() { CurrencyCode = "EUR", ConvFactor = 1 }, new() { CurrencyCode = "USD", ConvFactor = 1 }, new() { CurrencyCode = "CHF", ConvFactor = 100 } };
        _bnr.Rates = new()
        {
            new FxRate { Currency = "EUR", Date = Friday.ToDateTime(TimeOnly.MinValue), Rate = 5.3482m, RateUnit = 1 },
            new FxRate { Currency = "USD", Date = Friday.ToDateTime(TimeOnly.MinValue), Rate = 4.8782m, RateUnit = 1 },
            new FxRate { Currency = "CHF", Date = Friday.ToDateTime(TimeOnly.MinValue), Rate = 5.8334m, RateUnit = 1 }
        };
    }

    private Task<ImportRunResult> RunAsync()
        => new CurrencyRatesImportService(_config, new CurrencyImporterResolver(new[] { _bnr }), _ifs, _history, NullLogger<CurrencyRatesImportService>.Instance)
            .RunAsync(new ImportRunRequest { Environment = "TEST", Company = "SRL", Mode = ImportMode.Date, From = Friday, To = Friday }, CancellationToken.None);

    private static CurrencyRatesImportResponse Response(int successful, params (string Currency, string Message)[] errors)
        => new()
        {
            TotalRates = 3,
            SuccessfulRates = successful,
            FailedRates = errors.Length,
            Errors = errors.Select(error => new CurrencyRatesImportError { CurrencyCode = error.Currency, Message = error.Message }).ToList()
        };

    [Fact]
    public void BridgeConflictMessage_IsRecognisedAsAlreadyExisting()
    {
        Assert.True(CurrencyRatesImportService.IsAlreadyExists(new CurrencyRatesImportError { Message = ExistsMessage }));
        Assert.False(CurrencyRatesImportService.IsAlreadyExists(new CurrencyRatesImportError { Message = "ORA-20001: Currency code XYZ does not exist." }));
        Assert.False(CurrencyRatesImportService.IsAlreadyExists(new CurrencyRatesImportError { Message = "500 (Internal Server Error)" }));
    }

    [Fact]
    public async Task AllRatesAlreadyInIfs_IsSuccessWithNothingChanged()
    {
        _ifs.ImportBehaviour = _ => Response(0, ("EUR", ExistsMessage), ("USD", ExistsMessage), ("CHF", ExistsMessage));

        var result = await RunAsync();

        Assert.Equal(ImportRunStatus.Success, result.Status);
        Assert.Equal(ImportFailureKind.None, result.FailureKind);
        Assert.Equal(3, result.AlreadyExistingRates);
        Assert.Equal(0, result.FailedRates);
        Assert.Contains("already in IFS", result.Message);
        var date = Assert.Single(result.Dates);
        Assert.Empty(date.Errors);
        Assert.Equal(new[] { "EUR", "USD", "CHF" }, date.AlreadyExistingCurrencies);
        Assert.Equal(3, Assert.Single(_history.Added).AlreadyExistingRates);
    }

    [Fact]
    public async Task SomeNewSomeExisting_IsSuccess()
    {
        _ifs.ImportBehaviour = _ => Response(2, ("EUR", ExistsMessage));

        var result = await RunAsync();

        Assert.Equal(ImportRunStatus.Success, result.Status);
        Assert.Equal(2, result.SuccessfulRates);
        Assert.Equal(1, result.AlreadyExistingRates);
        Assert.Contains("2 rates imported", result.Message);
        Assert.Contains("1 already in IFS", result.Message);
    }

    [Fact]
    public async Task ExistingPlusRealError_IsPartialSuccessCountingOnlyRealFailures()
    {
        _ifs.ImportBehaviour = _ => Response(1, ("EUR", ExistsMessage), ("CHF", "ORA-20001: Currency rate type 1 is not valid."));

        var result = await RunAsync();

        Assert.Equal(ImportRunStatus.PartialSuccess, result.Status);
        Assert.Equal(1, result.FailedRates);
        Assert.Equal(1, result.AlreadyExistingRates);
        Assert.Equal("CHF", Assert.Single(result.Dates.Single().Errors).CurrencyCode);
    }

    [Fact]
    public async Task OnlyRealErrors_IsStillFailed()
    {
        _ifs.ImportBehaviour = _ => Response(0, ("EUR", "ORA-1"), ("USD", "ORA-2"), ("CHF", "ORA-3"));

        var result = await RunAsync();

        Assert.Equal(ImportRunStatus.Failed, result.Status);
        Assert.Equal(ImportFailureKind.IfsImport, result.FailureKind);
        Assert.Equal(3, result.FailedRates);
    }

    [Fact]
    public async Task HistoryDatabaseFromEarlierVersion_GetsNewColumn()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("import-history.db");
        await using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE import_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, started_at_utc TEXT NOT NULL, duration_ms INTEGER NOT NULL, trigger TEXT NOT NULL,
                    user_name TEXT NULL, environment TEXT NOT NULL, company TEXT NOT NULL, bank_module TEXT NOT NULL, mode TEXT NOT NULL,
                    date_from TEXT NULL, date_to TEXT NULL, status TEXT NOT NULL, failure_kind TEXT NOT NULL, total_rates INTEGER NOT NULL,
                    successful_rates INTEGER NOT NULL, failed_rates INTEGER NOT NULL, valid_from_dates TEXT NOT NULL,
                    missing_currencies TEXT NOT NULL, message TEXT NULL, details_json TEXT NULL);
                INSERT INTO import_runs (started_at_utc, duration_ms, trigger, environment, company, bank_module, mode, status, failure_kind,
                    total_rates, successful_rates, failed_rates, valid_from_dates, missing_currencies)
                VALUES ('2026-11-27T19:36:08Z', 10, 'Manual', 'TEST', 'SRL', 'BNR', 'Range', 'Success', 'None', 300, 300, 0, '', '');
                """;
            await create.ExecuteNonQueryAsync();
        }

        var store = new SqliteImportHistoryStore(path);
        await store.AddAsync(new ImportRunResult { Company = "SRL", Environment = "TEST", BankModule = "BNR", StartedAtUtc = DateTime.UtcNow, AlreadyExistingRates = 15, TotalRates = 15 }, CancellationToken.None);

        var runs = await store.GetRecentAsync("SRL", 10, CancellationToken.None);
        Assert.Equal(new[] { 15, 0 }, runs.Select(run => run.AlreadyExistingRates));
    }
}
