using System.Net;
using System.Text;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Tests.Fakes;

/// <summary>HTTP handler that serves canned responses by request path (no network access in tests).</summary>
public sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpResponseMessage>> _responses = new(StringComparer.OrdinalIgnoreCase);

    public List<string> RequestedPaths { get; } = new();

    public StubHttpHandler Respond(string pathAndQuery, string content, string mediaType = "text/xml", HttpStatusCode status = HttpStatusCode.OK)
    {
        _responses[pathAndQuery] = () => new HttpResponseMessage(status)
        {
            Content = new StringContent(content, Encoding.UTF8, mediaType)
        };
        return this;
    }

    public HttpClient CreateClient(string baseAddress) => new(this) { BaseAddress = new Uri(baseAddress) };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.PathAndQuery.TrimStart('/');
        RequestedPaths.Add(path);
        return Task.FromResult(_responses.TryGetValue(path, out var factory)
            ? factory()
            : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent($"no stub for {path}") });
    }
}

public sealed class FakeConfigStore : IImportConfigStore
{
    public WorkerScheduleFile File { get; set; } = new();

    public Task<WorkerScheduleFile> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(File);

    public Task<WorkerScheduleFile> SaveProfilesAsync(IReadOnlyList<CompanyImportProfile> profiles, CancellationToken cancellationToken)
    {
        File.CompanyProfiles = profiles.ToList();
        return Task.FromResult(File);
    }

    public Task<WorkerScheduleFile> SaveScheduleAsync(WorkerScheduleOptions schedule, CancellationToken cancellationToken)
    {
        File.WorkerSchedule = schedule;
        return Task.FromResult(File);
    }

    public Task<WorkerScheduleFile> SaveEnvironmentsAsync(IReadOnlyList<IfsEnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        File.IfsEnvironments = environments.ToList();
        return Task.FromResult(File);
    }

    public Task<bool> PersistMigrationsAsync(CancellationToken cancellationToken) => Task.FromResult(false);

    public static List<IfsEnvironmentDefinition> StandardEnvironments() => new()
    {
        new() { Code = "PROD", DisplayName = "PROD", IsProduction = true },
        new() { Code = "TEST", DisplayName = "TEST", IsDefault = true },
        new() { Code = "SZKOL", DisplayName = "SZKOL" }
    };
}

public sealed class FakeApiClient : ICurrencyRatesApiClient
{
    public List<CompanyCurrencyDefinition> Currencies { get; set; } = new();
    public Exception? CurrenciesError { get; set; }

    /// <summary>Returns the IFS response for a request; default: everything imported.</summary>
    public Func<CurrencyRatesImportRequest, CurrencyRatesImportResponse> ImportBehaviour { get; set; } =
        request => new CurrencyRatesImportResponse
        {
            TotalRates = request.Rates.Count,
            SuccessfulRates = request.Rates.Count
        };

    public List<(string Environment, string Company)> CurrencyRequests { get; } = new();
    public List<(string Environment, CurrencyRatesImportRequest Request)> ImportRequests { get; } = new();

    public Task<IReadOnlyList<CompanyCurrencyDefinition>> GetCompanyCurrenciesAsync(string environment, string company, CancellationToken cancellationToken)
    {
        CurrencyRequests.Add((environment, company));
        if (CurrenciesError is not null)
        {
            throw CurrenciesError;
        }

        return Task.FromResult<IReadOnlyList<CompanyCurrencyDefinition>>(Currencies);
    }

    /// <summary>Stored rates by (currency, ValidFrom); a missing key is a 404 (null).</summary>
    public Dictionary<(string Currency, DateOnly ValidFrom), IfsCurrencyRate> StoredRates { get; } = new();

    /// <summary>Currencies whose rate lookup throws, to simulate a failing API.</summary>
    public HashSet<string> FailingRateCurrencies { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Environment, string Company, string CurrencyType, string Currency, DateOnly ValidFrom)> RateRequests { get; } = new();

    public Task<IfsCurrencyRate?> GetRateAsync(string environment, string company, string currencyType, string currencyCode, DateOnly validFrom, CancellationToken cancellationToken)
    {
        lock (RateRequests)
        {
            RateRequests.Add((environment, company, currencyType, currencyCode, validFrom));
        }

        if (FailingRateCurrencies.Contains(currencyCode))
        {
            throw new HttpRequestException("CurrencyRates API returned 500: boom");
        }

        return Task.FromResult(StoredRates.TryGetValue((currencyCode, validFrom), out var rate) ? rate : null);
    }

    public Task<CurrencyRatesImportResponse> ImportRatesAsync(string environment, CurrencyRatesImportRequest request, CancellationToken cancellationToken)
    {
        ImportRequests.Add((environment, request));
        return Task.FromResult(ImportBehaviour(request));
    }
}

public sealed class FakeImporter : IBankCurrencyImporter
{
    public FakeImporter(string code, string refCurrency = "XXX", int rateDecimals = 4)
    {
        ModuleDefinition = new BankModuleDefinition
        {
            Code = code,
            DisplayName = $"{code} bank",
            DefaultRefCurrencyCode = refCurrency,
            RateDecimals = rateDecimals
        };
    }

    public BankModuleDefinition ModuleDefinition { get; }

    public List<FxRate> Rates { get; set; } = new();
    public Exception? Error { get; set; }
    public List<(DateTime? Start, DateTime? End, string? Currencies)> Calls { get; } = new();

    public Task<IEnumerable<FxRate>> ImportAsync(DateTime? startDate = null, DateTime? endDate = null, string? currencyNames = null)
    {
        Calls.Add((startDate, endDate, currencyNames));
        if (Error is not null)
        {
            throw Error;
        }

        return Task.FromResult<IEnumerable<FxRate>>(Rates);
    }

    public Task<BankAvailability> ProbeAsync(CancellationToken cancellationToken)
        => Task.FromResult(new BankAvailability { Code = ModuleDefinition.Code, Status = AvailabilityStatus.Up });
}

public sealed class FakeHistoryStore : IImportHistoryStore
{
    public List<ImportRunResult> Added { get; } = new();

    public Task<long> AddAsync(ImportRunResult result, CancellationToken cancellationToken)
    {
        Added.Add(result);
        return Task.FromResult((long)Added.Count);
    }

    /// <summary>Stored runs, newest first, returned by <see cref="GetRecentAsync"/>.</summary>
    public List<ImportHistoryEntry> Recent { get; } = new();

    public Task<IReadOnlyList<ImportHistoryEntry>> GetRecentAsync(string? company, int take, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ImportHistoryEntry>>(Recent
            .Where(run => string.IsNullOrWhiteSpace(company) || string.Equals(run.Company, company, StringComparison.OrdinalIgnoreCase))
            .Take(take)
            .ToList());

    public Task<IReadOnlyList<ImportHistoryEntry>> GetLatestPerCompanyAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ImportHistoryEntry>>(Array.Empty<ImportHistoryEntry>());

    public Task<IReadOnlyList<ImportHistoryEntry>> GetSinceAsync(DateTime sinceUtc, int take, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ImportHistoryEntry>>(Recent
            .Where(run => run.StartedAtUtc >= sinceUtc)
            .OrderBy(run => run.StartedAtUtc)
            .Take(take)
            .ToList());
}

/// <summary>Temporary directory deleted after the test.</summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcfx-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Path, true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}
