using System.Globalization;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;

namespace MultiCountryFxImporter.Worker;

/// <summary>
/// Runs the daily scheduled imports. The schedule and the company → bank assignment are read from
/// the importer database (importer.db) on every poll (no restart needed); the import itself is done by the shared
/// <see cref="ICurrencyRatesImportService"/>, the same pipeline as manual imports.
/// </summary>
public class Worker : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly ILogger<Worker> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IImportConfigStore _configStore;
    private readonly WorkerOptions _workerOptions;
    private readonly IWorkerRunStateStore _stateStore;
    private readonly Dictionary<string, DateOnly> _lastRunDates = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastConfigError;

    public Worker(
        ILogger<Worker> logger,
        IServiceProvider serviceProvider,
        IImportConfigStore configStore,
        IOptions<WorkerOptions> workerOptions,
        IWorkerRunStateStore stateStore)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _configStore = configStore;
        _workerOptions = workerOptions.Value;
        _stateStore = stateStore;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var persistedState = await _stateStore.ReadAsync(stoppingToken);
        foreach (var entry in persistedState)
        {
            _lastRunDates[entry.Key] = entry.Value;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunDueEntriesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Worker poll failed.");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task RunDueEntriesAsync(CancellationToken stoppingToken)
    {
        WorkerScheduleFile config;
        try
        {
            config = await _configStore.ReadAsync(stoppingToken);
            _lastConfigError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Log once per distinct error instead of every 30 s.
            if (_lastConfigError != ex.Message)
            {
                _lastConfigError = ex.Message;
                _logger.LogError(ex, "Cannot read import configuration; scheduled imports are paused.");
            }

            return;
        }

        var schedule = config.WorkerSchedule.Environments;
        var configuredKeys = new HashSet<string>(
            schedule.Select(BuildKey).Where(value => !string.IsNullOrWhiteSpace(value)),
            StringComparer.OrdinalIgnoreCase);

        var removedKeys = _lastRunDates.Keys.Where(key => !configuredKeys.Contains(key)).ToList();
        foreach (var key in removedKeys)
        {
            _lastRunDates.Remove(key);
        }

        if (removedKeys.Count > 0)
        {
            await _stateStore.WriteAsync(_lastRunDates, stoppingToken);
        }

        var now = DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(now.Date);
        foreach (var entry in schedule)
        {
            var key = BuildKey(entry);
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (!TimeOnly.TryParse(entry.RunAtLocalTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var runTime))
            {
                continue;
            }

            if (now < now.Date.Add(runTime.ToTimeSpan()))
            {
                continue;
            }

            if (_lastRunDates.TryGetValue(key, out var lastRun) && lastRun == today)
            {
                continue;
            }

            await RunEntryAsync(entry, config, stoppingToken);
            _lastRunDates[key] = today;
            await _stateStore.WriteAsync(_lastRunDates, stoppingToken);
        }
    }

    private async Task RunEntryAsync(WorkerScheduleEntry entry, WorkerScheduleFile config, CancellationToken stoppingToken)
    {
        var company = ResolveCompany(entry);
        var profile = config.CompanyProfiles
            .FirstOrDefault(item => string.Equals(item.Company, company, StringComparison.OrdinalIgnoreCase));
        if (profile is not null &&
            !string.IsNullOrWhiteSpace(entry.BankModule) &&
            !string.Equals(entry.BankModule, profile.BankModule, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Schedule entry {Environment}/{Company} still names bank {EntryBank}; the company profile bank {ProfileBank} is used.",
                entry.Environment,
                company,
                entry.BankModule,
                profile.BankModule);
        }

        _logger.LogInformation("Starting scheduled import for {Company} in {Environment}.", company, entry.Environment);

        using var scope = _serviceProvider.CreateScope();
        var importService = scope.ServiceProvider.GetRequiredService<ICurrencyRatesImportService>();
        await importService.RunAsync(
            new ImportRunRequest
            {
                Environment = entry.Environment,
                Company = company,
                Mode = ImportMode.Current,
                Trigger = ImportTrigger.Scheduler,
                User = "worker"
            },
            stoppingToken);
    }

    private string ResolveCompany(WorkerScheduleEntry entry)
        => (!string.IsNullOrWhiteSpace(entry.Company) ? entry.Company : _workerOptions.Company).Trim().ToUpperInvariant();

    private string BuildKey(WorkerScheduleEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Environment))
        {
            return string.Empty;
        }

        var company = ResolveCompany(entry);
        return string.IsNullOrWhiteSpace(company)
            ? string.Empty
            : SqliteWorkerRunStateStore.BuildKey(entry.Environment, company);
    }
}
