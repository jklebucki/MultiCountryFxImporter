using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MultiCountryFxImporter.Api.Services;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Controllers;

/// <summary>
/// Dashboard data. Public (read-only): anonymous visitors get the cached status only (no forced re-check of banks/IFS)
/// and no user names in the import history.
/// </summary>
[ApiController]
[Route("api/dashboard")]
[AllowAnonymous]
public class DashboardController : ControllerBase
{
    private readonly BankStatusService _statusService;
    private readonly IImportConfigStore _configStore;
    private readonly IImportHistoryStore _historyStore;
    private readonly ICurrencyImporterResolver _importerResolver;
    private readonly ILogger<DashboardController> _logger;

    public DashboardController(
        BankStatusService statusService,
        IImportConfigStore configStore,
        IImportHistoryStore historyStore,
        ICurrencyImporterResolver importerResolver,
        ILogger<DashboardController> logger)
    {
        _statusService = statusService;
        _configStore = configStore;
        _historyStore = historyStore;
        _importerResolver = importerResolver;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<DashboardResponse>> Get([FromQuery] bool refresh, CancellationToken cancellationToken)
    {
        var isAuthenticated = User.Identity?.IsAuthenticated == true;
        // Forcing a re-check of the banks and IFS is an action: signed-in users only.
        var statusTask = _statusService.GetAsync(refresh && isAuthenticated, cancellationToken);
        var config = await _configStore.ReadAsync(cancellationToken);

        IReadOnlyList<ImportHistoryEntry> latestRuns;
        try
        {
            latestRuns = await _historyStore.GetLatestPerCompanyAsync(cancellationToken);
            if (!isAuthenticated)
            {
                latestRuns = latestRuns.Select(WithoutUser).ToList();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot read import history.");
            latestRuns = Array.Empty<ImportHistoryEntry>();
        }

        var status = await statusTask;
        var bankNames = _importerResolver.GetAvailableModules()
            .ToDictionary(module => module.Code, module => module.DisplayName, StringComparer.OrdinalIgnoreCase);

        var companies = config.CompanyProfiles
            .OrderBy(profile => profile.Company, StringComparer.OrdinalIgnoreCase)
            .Select(profile => new DashboardCompany(
                profile.Company,
                profile.DisplayName,
                profile.BankModule,
                bankNames.TryGetValue(profile.BankModule, out var bankName) ? bankName : profile.BankModule,
                profile.Enabled,
                profile.Environments,
                config.WorkerSchedule.Environments
                    .Where(entry => string.Equals(entry.Company, profile.Company, StringComparison.OrdinalIgnoreCase))
                    .Select(entry => new DashboardScheduleEntry(entry.Environment, entry.RunAtLocalTime))
                    .OrderBy(entry => entry.RunAtLocalTime, StringComparer.Ordinal)
                    .ToList(),
                latestRuns
                    .Where(run => string.Equals(run.Company, profile.Company, StringComparison.OrdinalIgnoreCase))
                    .ToList()))
            .ToList();

        return Ok(new DashboardResponse(
            status.CheckedAtUtc,
            BankStatusService.CacheDuration.TotalSeconds,
            status.Banks,
            status.Ifs,
            companies,
            config.ProfilesMigratedFromLegacy));
    }

    /// <summary>History entry without the name of the user who started it (for anonymous visitors).</summary>
    internal static ImportHistoryEntry WithoutUser(ImportHistoryEntry run)
        => new()
        {
            Id = run.Id,
            StartedAtUtc = run.StartedAtUtc,
            DurationMs = run.DurationMs,
            Trigger = run.Trigger,
            User = null,
            Environment = run.Environment,
            Company = run.Company,
            BankModule = run.BankModule,
            Mode = run.Mode,
            From = run.From,
            To = run.To,
            Status = run.Status,
            FailureKind = run.FailureKind,
            TotalRates = run.TotalRates,
            SuccessfulRates = run.SuccessfulRates,
            FailedRates = run.FailedRates,
            AlreadyExistingRates = run.AlreadyExistingRates,
            ValidFromDates = run.ValidFromDates,
            MissingCurrencies = run.MissingCurrencies,
            Message = run.Message
        };
}

public sealed record DashboardResponse(
    DateTime CheckedAtUtc,
    double CacheSeconds,
    IReadOnlyList<BankAvailability> Banks,
    IReadOnlyList<IfsAvailability> Ifs,
    IReadOnlyList<DashboardCompany> Companies,
    bool ProfilesMigratedFromLegacy);

public sealed record DashboardCompany(
    string Company,
    string DisplayName,
    string BankModule,
    string BankDisplayName,
    bool Enabled,
    IReadOnlyList<string> Environments,
    IReadOnlyList<DashboardScheduleEntry> Schedule,
    IReadOnlyList<ImportHistoryEntry> LatestRuns);

public sealed record DashboardScheduleEntry(string Environment, string RunAtLocalTime);
