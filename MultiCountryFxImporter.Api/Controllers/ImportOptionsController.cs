using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;

namespace MultiCountryFxImporter.Api.Controllers;

[ApiController]
[Route("api/import-options")]
[Authorize]
public class ImportOptionsController : ControllerBase
{
    private readonly CurrencyRatesApiOptions _apiOptions;
    private readonly ICurrencyImporterResolver _importerResolver;
    private readonly IImportConfigStore _configStore;

    public ImportOptionsController(
        IOptions<CurrencyRatesApiOptions> apiOptions,
        ICurrencyImporterResolver importerResolver,
        IImportConfigStore configStore)
    {
        _apiOptions = apiOptions.Value;
        _importerResolver = importerResolver;
        _configStore = configStore;
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var modules = _importerResolver.GetAvailableModules()
            .Select(module => new ImportBankModuleOption(module.Code, module.DisplayName, module.DefaultRefCurrencyCode))
            .ToList();

        var defaultBankModule = modules
            .Select(module => module.Code)
            .FirstOrDefault(code => string.Equals(code, _importerResolver.DefaultModuleCode, StringComparison.OrdinalIgnoreCase))
            ?? modules.FirstOrDefault()?.Code
            ?? _importerResolver.DefaultModuleCode;

        var environments = _apiOptions.GetEnvironments();
        var config = await _configStore.ReadAsync(cancellationToken);

        return Ok(new ImportOptionsResponse(
            _apiOptions.FindEnvironment(_apiOptions.DefaultIfsEnvironment) ?? environments.FirstOrDefault() ?? "TEST",
            environments,
            defaultBankModule,
            modules,
            config.CompanyProfiles,
            Enum.GetNames<ValidFromPolicy>(),
            CurrencyRatesImportService.MaxRangeDays));
    }
}

public sealed record ImportOptionsResponse(
    string DefaultEnvironment,
    IReadOnlyList<string> AvailableEnvironments,
    string DefaultBankModule,
    IReadOnlyList<ImportBankModuleOption> AvailableBankModules,
    IReadOnlyList<CompanyImportProfile> CompanyProfiles,
    IReadOnlyList<string> ValidFromPolicies,
    int MaxRangeDays);

public sealed record ImportBankModuleOption(string Code, string DisplayName, string DefaultRefCurrencyCode);
