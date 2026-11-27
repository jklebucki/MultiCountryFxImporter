using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;
using MultiCountryFxImporter.Infrastructure;

namespace MultiCountryFxImporter.Api.Controllers;

/// <summary>
/// Company → bank assignment and the IFS import parameters, the same set of fields for every company.
/// </summary>
[ApiController]
[Route("api/company-profiles")]
[Authorize]
public partial class CompanyProfilesController : ControllerBase
{
    private readonly IImportConfigStore _configStore;
    private readonly ICurrencyImporterResolver _importerResolver;
    private readonly CurrencyRatesApiOptions _apiOptions;

    public CompanyProfilesController(
        IImportConfigStore configStore,
        ICurrencyImporterResolver importerResolver,
        IOptions<CurrencyRatesApiOptions> apiOptions)
    {
        _configStore = configStore;
        _importerResolver = importerResolver;
        _apiOptions = apiOptions.Value;
    }

    [HttpGet]
    public async Task<ActionResult<CompanyProfilesResponse>> Get(CancellationToken cancellationToken)
    {
        var file = await _configStore.ReadAsync(cancellationToken);
        return Ok(new CompanyProfilesResponse(file.CompanyProfiles, file.ProfilesMigratedFromLegacy));
    }

    [HttpPut]
    [Authorize(Roles = "Admin,PowerAdmin")]
    public async Task<IActionResult> Put([FromBody] List<CompanyImportProfile> profiles, CancellationToken cancellationToken)
    {
        var current = await _configStore.ReadAsync(cancellationToken);
        var errors = Validate(profiles, current.WorkerSchedule.Environments);
        if (errors.Count > 0)
        {
            return BadRequest(new { errors });
        }

        var saved = await _configStore.SaveProfilesAsync(profiles, cancellationToken);
        return Ok(new CompanyProfilesResponse(saved.CompanyProfiles, false));
    }

    private List<string> Validate(IReadOnlyList<CompanyImportProfile> profiles, IReadOnlyList<WorkerScheduleEntry> schedule)
    {
        var errors = new List<string>();
        var supportedBanks = _importerResolver.GetAvailableModules()
            .Select(module => module.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var environments = _apiOptions.GetEnvironments();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var profile in profiles)
        {
            var company = profile.Company?.Trim() ?? string.Empty;
            if (company.Length == 0)
            {
                errors.Add("Company code is required.");
                continue;
            }

            if (!seen.Add(company))
            {
                errors.Add($"Company '{company}' is defined more than once.");
            }

            if (string.IsNullOrWhiteSpace(profile.BankModule) ||
                !supportedBanks.Contains(BankModuleCatalog.NormalizeCode(profile.BankModule)))
            {
                errors.Add($"Company '{company}': bank '{profile.BankModule}' is not supported ({string.Join(", ", supportedBanks)}).");
            }

            if (string.IsNullOrWhiteSpace(profile.CurrencyType))
            {
                errors.Add($"Company '{company}': currency type is required.");
            }

            if (profile.DefaultDirectCurrencyRateRound is < 0 or > 10)
            {
                errors.Add($"Company '{company}': default rounding must be between 0 and 10.");
            }

            if (!string.IsNullOrWhiteSpace(profile.RefCurrencyCode) && !CurrencyCodeRegex().IsMatch(profile.RefCurrencyCode.Trim()))
            {
                errors.Add($"Company '{company}': reference currency '{profile.RefCurrencyCode}' must be a 3-letter ISO code.");
            }

            foreach (var env in profile.Environments ?? new List<string>())
            {
                if (_apiOptions.FindEnvironment(env) is null)
                {
                    errors.Add($"Company '{company}': environment '{env}' is not configured ({string.Join(", ", environments)}).");
                }
            }
        }

        var scheduledCompanies = schedule
            .Select(entry => entry.Company)
            .Where(company => !string.IsNullOrWhiteSpace(company))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var company in scheduledCompanies)
        {
            if (!seen.Contains(company))
            {
                errors.Add($"Company '{company}' is used in the worker schedule; remove its schedule entries before deleting the profile.");
            }
        }

        return errors;
    }

    [GeneratedRegex("^[A-Za-z]{3}$")]
    private static partial Regex CurrencyCodeRegex();
}

public sealed record CompanyProfilesResponse(IReadOnlyList<CompanyImportProfile> Profiles, bool MigratedFromLegacy);
