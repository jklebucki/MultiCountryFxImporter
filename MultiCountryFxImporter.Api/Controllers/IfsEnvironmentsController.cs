using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Controllers;

/// <summary>
/// IFS environments managed in the application (stored in worker-schedule.json, imported once from
/// appsettings CurrencyRatesApi:AvailableEnvironments). The code is the environment name of the CurrencyRates API.
/// </summary>
[ApiController]
[Route("api/ifs-environments")]
[Authorize]
public partial class IfsEnvironmentsController : ControllerBase
{
    private readonly IImportConfigStore _configStore;

    public IfsEnvironmentsController(IImportConfigStore configStore)
    {
        _configStore = configStore;
    }

    [HttpGet]
    public async Task<ActionResult<IfsEnvironmentsResponse>> Get(CancellationToken cancellationToken)
    {
        var file = await _configStore.ReadAsync(cancellationToken);
        return Ok(ToResponse(file));
    }

    [HttpPut]
    [Authorize(Roles = "Admin,PowerAdmin")]
    public async Task<IActionResult> Put([FromBody] List<IfsEnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var current = await _configStore.ReadAsync(cancellationToken);
        var errors = Validate(environments, current);
        if (errors.Count > 0)
        {
            return BadRequest(new { errors });
        }

        var saved = await _configStore.SaveEnvironmentsAsync(environments, cancellationToken);
        return Ok(ToResponse(saved));
    }

    private static IfsEnvironmentsResponse ToResponse(WorkerScheduleFile file)
        => new(
            file.IfsEnvironments,
            file.EnvironmentsMigratedFromSettings,
            file.IfsEnvironments.ToDictionary(
                env => env.Code,
                env => new IfsEnvironmentUsage(
                    file.WorkerSchedule.Environments
                        .Where(entry => string.Equals(entry.Environment, env.Code, StringComparison.OrdinalIgnoreCase))
                        .Select(entry => $"{entry.Company} {entry.RunAtLocalTime}")
                        .ToList(),
                    file.CompanyProfiles
                        .Where(profile => profile.Environments.Any(code => string.Equals(code, env.Code, StringComparison.OrdinalIgnoreCase)))
                        .Select(profile => profile.Company)
                        .ToList()),
                StringComparer.OrdinalIgnoreCase));

    internal static List<string> Validate(IReadOnlyList<IfsEnvironmentDefinition> environments, WorkerScheduleFile current)
    {
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var env in environments)
        {
            var code = env.Code?.Trim() ?? string.Empty;
            if (code.Length == 0)
            {
                errors.Add("Environment code is required.");
                continue;
            }

            if (!CodeRegex().IsMatch(code))
            {
                errors.Add($"Environment code '{code}' may contain only letters, digits, '-' and '_' (max 30 characters).");
            }

            if (!seen.Add(code))
            {
                errors.Add($"Environment '{code}' is defined more than once.");
            }
        }

        if (!environments.Any(env => env.Enabled))
        {
            errors.Add("At least one environment must be enabled.");
        }

        if (environments.Count(env => env.Enabled && env.IsDefault) > 1)
        {
            errors.Add("Only one environment can be the default.");
        }

        if (environments.Any(env => env.IsDefault && !env.Enabled))
        {
            errors.Add("The default environment must be enabled.");
        }

        IfsEnvironmentDefinition? Find(string code)
            => environments.FirstOrDefault(env => string.Equals(env.Code?.Trim(), code, StringComparison.OrdinalIgnoreCase));

        foreach (var entry in current.WorkerSchedule.Environments)
        {
            var env = Find(entry.Environment);
            if (env is null)
            {
                errors.Add($"Environment '{entry.Environment}' is used by the worker schedule ({entry.Company} {entry.RunAtLocalTime}); remove the schedule entry first.");
            }
            else if (!env.Enabled)
            {
                errors.Add($"Environment '{entry.Environment}' cannot be disabled: it is used by the worker schedule ({entry.Company} {entry.RunAtLocalTime}).");
            }
        }

        foreach (var profile in current.CompanyProfiles)
        {
            foreach (var code in profile.Environments.Where(code => Find(code) is null))
            {
                errors.Add($"Environment '{code}' is allowed for company '{profile.Company}'; remove it from the company first.");
            }
        }

        return errors.Distinct().ToList();
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,30}$")]
    private static partial Regex CodeRegex();
}

public sealed record IfsEnvironmentsResponse(
    IReadOnlyList<IfsEnvironmentDefinition> Environments,
    bool MigratedFromSettings,
    IReadOnlyDictionary<string, IfsEnvironmentUsage> Usage);

public sealed record IfsEnvironmentUsage(IReadOnlyList<string> Schedule, IReadOnlyList<string> Companies);
