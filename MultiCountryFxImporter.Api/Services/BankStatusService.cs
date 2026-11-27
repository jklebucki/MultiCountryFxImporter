using System.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;

namespace MultiCountryFxImporter.Api.Services;

public sealed class BankStatusSnapshot
{
    public DateTime CheckedAtUtc { get; set; }
    public List<BankAvailability> Banks { get; set; } = new();
    public List<IfsAvailability> Ifs { get; set; } = new();
}

/// <summary>
/// Checks bank sources and the IFS CurrencyRates API per environment. Results are cached so that
/// dashboard refreshes send at most one request per source every <see cref="CacheDuration"/>
/// (a forced refresh is honoured at most every 30 s).
/// </summary>
public sealed class BankStatusService
{
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromSeconds(30);
    private const string CacheKey = "bank-status-snapshot";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMemoryCache _cache;
    private readonly IImportConfigStore _configStore;
    private readonly CurrencyRatesApiOptions _apiOptions;
    private readonly ILogger<BankStatusService> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public BankStatusService(
        IServiceScopeFactory scopeFactory,
        IMemoryCache cache,
        IImportConfigStore configStore,
        IOptions<CurrencyRatesApiOptions> apiOptions,
        ILogger<BankStatusService> logger)
    {
        _scopeFactory = scopeFactory;
        _cache = cache;
        _configStore = configStore;
        _apiOptions = apiOptions.Value;
        _logger = logger;
    }

    public async Task<BankStatusSnapshot> GetAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (TryGetCached(forceRefresh, out var cached))
        {
            return cached;
        }

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            if (TryGetCached(forceRefresh, out cached))
            {
                return cached;
            }

            // Not tied to the HTTP request: a closed browser tab must not abort the shared check.
            var snapshot = await BuildSnapshotAsync(CancellationToken.None);
            _cache.Set(CacheKey, snapshot, CacheDuration);
            return snapshot;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private bool TryGetCached(bool forceRefresh, out BankStatusSnapshot snapshot)
    {
        if (_cache.TryGetValue(CacheKey, out BankStatusSnapshot? cached) && cached is not null &&
            (!forceRefresh || DateTime.UtcNow - cached.CheckedAtUtc < MinRefreshInterval))
        {
            snapshot = cached;
            return true;
        }

        snapshot = null!;
        return false;
    }

    private async Task<BankStatusSnapshot> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<ICurrencyImporterResolver>();
        var apiClient = scope.ServiceProvider.GetRequiredService<ICurrencyRatesApiClient>();

        var bankTasks = resolver.GetAvailableModules()
            .Select(module => resolver.Resolve(module.Code).ProbeAsync(cancellationToken))
            .ToList();

        List<CompanyImportProfile> profiles;
        try
        {
            profiles = (await _configStore.ReadAsync(cancellationToken)).CompanyProfiles;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot read company profiles for the IFS status check.");
            profiles = new List<CompanyImportProfile>();
        }

        var ifsTasks = _apiOptions.GetEnvironments()
            .Select(env => ProbeIfsAsync(apiClient, env, profiles, cancellationToken))
            .ToList();

        var banks = await Task.WhenAll(bankTasks);
        var ifs = await Task.WhenAll(ifsTasks);

        return new BankStatusSnapshot
        {
            CheckedAtUtc = DateTime.UtcNow,
            Banks = banks.OrderBy(bank => bank.Code, StringComparer.OrdinalIgnoreCase).ToList(),
            Ifs = ifs.ToList()
        };
    }

    private static async Task<IfsAvailability> ProbeIfsAsync(
        ICurrencyRatesApiClient apiClient,
        string environment,
        IReadOnlyList<CompanyImportProfile> profiles,
        CancellationToken cancellationToken)
    {
        var result = new IfsAvailability { Environment = environment, CheckedAtUtc = DateTime.UtcNow };
        var company = profiles
            .Where(profile => profile.Enabled)
            .FirstOrDefault(profile => profile.Environments.Count == 0 ||
                                       profile.Environments.Any(env => string.Equals(env, environment, StringComparison.OrdinalIgnoreCase)))
            ?.Company;

        if (company is null)
        {
            result.Status = AvailabilityStatus.Unknown;
            result.Message = "No enabled company profile for this environment.";
            return result;
        }

        result.ProbeCompany = company;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(BankProbe.DefaultTimeout);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var currencies = await apiClient.GetCompanyCurrenciesAsync(environment, company, timeout.Token);
            result.LatencyMs = stopwatch.ElapsedMilliseconds;
            result.CurrencyCount = currencies.Count;
            result.Status = currencies.Count > 0 ? AvailabilityStatus.Up : AvailabilityStatus.Stale;
            if (currencies.Count == 0)
            {
                result.Message = $"IFS returned no currencies for {company}.";
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            result.LatencyMs = stopwatch.ElapsedMilliseconds;
            result.Status = AvailabilityStatus.Down;
            result.Message = $"No response within {BankProbe.DefaultTimeout.TotalSeconds:0} s.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.LatencyMs = stopwatch.ElapsedMilliseconds;
            result.Status = AvailabilityStatus.Down;
            result.Message = ex.Message;
        }

        return result;
    }
}
