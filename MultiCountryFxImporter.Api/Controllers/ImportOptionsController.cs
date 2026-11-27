using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;

namespace MultiCountryFxImporter.Api.Controllers;

[ApiController]
[Route("api/import-options")]
[Authorize]
public class ImportOptionsController : ControllerBase
{
    private readonly ICurrencyImporterResolver _importerResolver;
    private readonly IImportConfigStore _configStore;

    public ImportOptionsController(ICurrencyImporterResolver importerResolver, IImportConfigStore configStore)
    {
        _importerResolver = importerResolver;
        _configStore = configStore;
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        // The worker schedules in the server's local time zone, so publication times are converted to it.
        var serverZone = TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var modules = _importerResolver.GetAvailableModules()
            .Select(module => new ImportBankModuleOption(
                module.Code,
                module.DisplayName,
                module.DefaultRefCurrencyCode,
                module.RateDecimals,
                module.PublicationTime.ToString("HH:mm", CultureInfo.InvariantCulture),
                module.PublicationTimeZoneId,
                PublicationSchedule.PublicationTimeIn(module, today, serverZone).ToString("HH:mm", CultureInfo.InvariantCulture),
                PublicationSchedule.SuggestedRunTime(module, today, serverZone).ToString("HH:mm:ss", CultureInfo.InvariantCulture)))
            .ToList();

        var defaultBankModule = modules
            .Select(module => module.Code)
            .FirstOrDefault(code => string.Equals(code, _importerResolver.DefaultModuleCode, StringComparison.OrdinalIgnoreCase))
            ?? modules.FirstOrDefault()?.Code
            ?? _importerResolver.DefaultModuleCode;

        var config = await _configStore.ReadAsync(cancellationToken);
        var environments = config.GetEnabledEnvironments();

        return Ok(new ImportOptionsResponse(
            config.GetDefaultEnvironment()?.Code ?? string.Empty,
            environments.Select(env => env.Code).ToList(),
            environments.Select(env => new ImportEnvironmentOption(env.Code, env.DisplayName, env.IsProduction, env.IsDefault)).ToList(),
            defaultBankModule,
            modules,
            config.CompanyProfiles,
            Enum.GetNames<ValidFromPolicy>(),
            CurrencyRatesImportService.MaxRangeDays,
            serverZone.Id,
            (int)PublicationSchedule.SuggestionOffset.TotalMinutes));
    }
}

public sealed record ImportOptionsResponse(
    string DefaultEnvironment,
    IReadOnlyList<string> AvailableEnvironments,
    IReadOnlyList<ImportEnvironmentOption> IfsEnvironments,
    string DefaultBankModule,
    IReadOnlyList<ImportBankModuleOption> AvailableBankModules,
    IReadOnlyList<CompanyImportProfile> CompanyProfiles,
    IReadOnlyList<string> ValidFromPolicies,
    int MaxRangeDays,
    string ServerTimeZone,
    int ScheduleOffsetMinutes);

/// <summary>Environment info for the import UI (no connection details or secrets).</summary>
public sealed record ImportEnvironmentOption(string Code, string DisplayName, bool IsProduction, bool IsDefault);

/// <param name="PublicationTime">Bank's publication time in its own time zone (<paramref name="PublicationTimeZoneId"/>).</param>
/// <param name="ServerPublicationTime">The same moment in the server's local time zone (the worker's clock).</param>
/// <param name="SuggestedRunAtLocalTime">Suggested worker run time: server publication time + 10 minutes.</param>
public sealed record ImportBankModuleOption(
    string Code,
    string DisplayName,
    string DefaultRefCurrencyCode,
    int RateDecimals,
    string PublicationTime,
    string PublicationTimeZoneId,
    string ServerPublicationTime,
    string SuggestedRunAtLocalTime);
