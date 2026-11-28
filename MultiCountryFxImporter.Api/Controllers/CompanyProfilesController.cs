using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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

    public CompanyProfilesController(IImportConfigStore configStore, ICurrencyImporterResolver importerResolver)
    {
        _configStore = configStore;
        _importerResolver = importerResolver;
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
        var errors = Validate(profiles, current);
        if (errors.Count > 0)
        {
            return BadRequest(new { errors });
        }

        var saved = await _configStore.SaveProfilesAsync(profiles, cancellationToken);
        return Ok(new CompanyProfilesResponse(saved.CompanyProfiles, false));
    }

    /// <summary>
    /// Read-only check of the saved company's currency setup in one IFS environment and of its newest stored rates.
    /// </summary>
    [HttpGet("{company}/currency-check/{environment}")]
    [Authorize(Roles = "Admin,PowerAdmin")]
    public async Task<ActionResult<CompanyCurrencyCheckResult>> CurrencyCheck(
        string company,
        string environment,
        [FromServices] ICompanyCurrencyCheckService checkService,
        CancellationToken cancellationToken)
    {
        var result = await checkService.CheckAsync(company, environment, cancellationToken);
        if (result is null)
        {
            return NotFound(new
            {
                message = $"Company '{company}' or environment '{environment}' is not saved. Save the company first, then run the check."
            });
        }

        return Ok(result);
    }

    private List<string> Validate(IReadOnlyList<CompanyImportProfile> profiles, WorkerScheduleFile current)
    {
        var schedule = current.WorkerSchedule.Environments;
        var errors = new List<string>();
        var supportedBanks = _importerResolver.GetAvailableModules()
            .Select(module => module.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var environments = current.IfsEnvironments.Select(env => env.Code).ToList();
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
                if (current.FindEnvironment(env, includeDisabled: true) is null)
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
