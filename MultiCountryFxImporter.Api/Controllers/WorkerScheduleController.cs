using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Controllers;

[ApiController]
[Route("api/worker-schedule")]
[Authorize(Roles = "Admin,PowerAdmin")]
public class WorkerScheduleController : ControllerBase
{
    private readonly IImportConfigStore _configStore;

    public WorkerScheduleController(IImportConfigStore configStore)
    {
        _configStore = configStore;
    }

    [HttpGet]
    public async Task<ActionResult<WorkerScheduleFile>> Get(CancellationToken cancellationToken)
        => Ok((await _configStore.ReadAsync(cancellationToken)).WithoutSecrets());

    /// <summary>
    /// Saves the schedule only (<c>workerSchedule</c>); company profiles are managed via <c>/api/company-profiles</c>.
    /// </summary>
    [HttpPut]
    public async Task<IActionResult> Put([FromBody] WorkerScheduleFile scheduleFile, CancellationToken cancellationToken)
    {
        var schedule = scheduleFile.WorkerSchedule ?? new WorkerScheduleOptions();
        var current = await _configStore.ReadAsync(cancellationToken);
        var errors = Validate(schedule, current);
        if (errors.Count > 0)
        {
            return BadRequest(new { errors });
        }

        return Ok((await _configStore.SaveScheduleAsync(schedule, cancellationToken)).WithoutSecrets());
    }

    private static List<string> Validate(WorkerScheduleOptions schedule, WorkerScheduleFile current)
    {
        var profiles = current.CompanyProfiles;
        var errors = new List<string>();
        var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in schedule.Environments ?? new List<WorkerScheduleEntry>())
        {
            var definition = current.FindEnvironment(entry.Environment, includeDisabled: true);
            if (definition is null)
            {
                errors.Add($"Environment '{entry.Environment}' is not configured.");
                continue;
            }

            if (!definition.Enabled)
            {
                errors.Add($"Environment '{definition.Code}' is disabled.");
                continue;
            }

            var environment = definition.Code;

            entry.Environment = environment;
            var company = entry.Company?.Trim().ToUpperInvariant() ?? string.Empty;
            if (company.Length == 0)
            {
                errors.Add($"Company is required for environment '{environment}'.");
                continue;
            }

            entry.Company = company;
            var profile = profiles.FirstOrDefault(item => string.Equals(item.Company, company, StringComparison.OrdinalIgnoreCase));
            if (profile is null)
            {
                errors.Add($"Company '{company}' has no import profile; assign a bank on the Companies page first.");
            }
            else if (!profile.Enabled)
            {
                errors.Add($"Company '{company}' is disabled.");
            }
            else if (profile.Environments.Count > 0 &&
                     !profile.Environments.Any(env => string.Equals(env, environment, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"Company '{company}' is not enabled for environment '{environment}'.");
            }

            if (!TimeOnly.TryParse(entry.RunAtLocalTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                errors.Add($"RunAtLocalTime '{entry.RunAtLocalTime}' is invalid for {environment}/{company}.");
            }

            if (!seenEntries.Add($"{environment}|{company}"))
            {
                errors.Add($"Environment '{environment}' and company '{company}' are scheduled more than once.");
            }
        }

        return errors;
    }
}
