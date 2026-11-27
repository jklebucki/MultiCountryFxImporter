using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Controllers;

/// <summary>
/// Legacy manual import endpoints, kept for existing callers. They use the same pipeline as <c>POST /api/imports</c>;
/// the bank comes from the company profile and an explicit <c>bankModule</c> that differs from it is rejected.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "Admin,PowerAdmin")]
public class CurrencyRatesImportController : ControllerBase
{
    private readonly ICurrencyRatesImportService _importService;
    private readonly CurrencyRatesApiOptions _apiOptions;

    public CurrencyRatesImportController(
        ICurrencyRatesImportService importService,
        IOptions<CurrencyRatesApiOptions> apiOptions)
    {
        _importService = importService;
        _apiOptions = apiOptions.Value;
    }

    [Obsolete("Use POST /api/imports.")]
    [HttpPost("current")]
    public Task<IActionResult> ImportCurrent(
        [FromQuery] string company,
        [FromQuery] string? environment,
        [FromQuery] string? bankModule,
        CancellationToken cancellationToken)
        => RunAsync(company, environment, bankModule, null, cancellationToken);

    [Obsolete("Use POST /api/imports.")]
    [HttpPost("date")]
    public Task<IActionResult> ImportForDate(
        [FromQuery] string company,
        [FromQuery] string date,
        [FromQuery] string? environment,
        [FromQuery] string? bankModule,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(date) ||
            !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
        {
            return Task.FromResult<IActionResult>(BadRequest("date must be in yyyy-MM-dd format"));
        }

        return RunAsync(company, environment, bankModule, parsedDate, cancellationToken);
    }

    private async Task<IActionResult> RunAsync(
        string company,
        string? environment,
        string? bankModule,
        DateOnly? date,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(company))
        {
            return BadRequest("company is required");
        }

        var resolvedEnvironment = _apiOptions.FindEnvironment(
            string.IsNullOrWhiteSpace(environment) ? _apiOptions.DefaultIfsEnvironment : environment);
        if (resolvedEnvironment is null)
        {
            return BadRequest($"environment '{environment}' is not configured");
        }

        var result = await _importService.RunAsync(
            new ImportRunRequest
            {
                Environment = resolvedEnvironment,
                Company = company,
                Mode = date.HasValue ? ImportMode.Date : ImportMode.Current,
                From = date,
                To = date,
                Trigger = ImportTrigger.Api,
                User = User.Identity?.Name,
                ExpectedBankModule = bankModule
            },
            cancellationToken);

        return this.ToActionResult(result);
    }
}
